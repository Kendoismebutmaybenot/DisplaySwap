// DisplaySwap UI: WPF window (XAML loaded at runtime), tray icon, global hotkeys, CLI.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using WF = System.Windows.Forms;
using SD = System.Drawing;

[assembly: AssemblyTitle("DisplaySwap")]
[assembly: AssemblyProduct("DisplaySwap")]
[assembly: AssemblyDescription("Switch between saved monitor/TV setups, with HDR, colour profiles and sound")]
[assembly: AssemblyVersion("1.5.0.0")]
[assembly: AssemblyFileVersion("1.5.0.0")]

namespace DisplaySwap
{
    public static class Program
    {
        public const string Version = "1.5.0";

        /// <summary>Remember where DisplaySwap.exe lives (HKCU\Software\DisplaySwap\ExePath) so the Playnite
        /// extension can find it wherever the user unzipped it.</summary>
        static void RegisterLocation()
        {
            try {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\DisplaySwap"))
                    k.SetValue("ExePath", Assembly.GetExecutingAssembly().Location);
            } catch { }
        }

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        const string MutexName = "DisplaySwap.SingleInstance.v1";
        const string ShowEventName = "DisplaySwap.ShowWindow.v1";

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length > 0) AttachConsole(-1);
            if (!Demo.On) RegisterLocation();
            string apply = null; bool tray = false, remember = false; int updatedFrom = 0;
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i].ToLowerInvariant();
                if ((a == "--apply" || a == "-a" || a == "/apply") && i + 1 < args.Length) apply = args[++i];
                else if (a == "--tray") tray = true;
                else if (a == "--after-update" && i + 1 < args.Length) int.TryParse(args[++i], out updatedFrom);
                else if (a == "--remember") remember = true;
                else if (a == "--restore") return RestoreFromCommandLine();
                else if (a == "--make-icon" && i + 1 < args.Length) { IconMaker.WriteIco(args[++i]); return 0; }
                else if (a == "--version") { Console.WriteLine("DisplaySwap " + Version); return 0; }
                else if (a == "--check-update")
                {
                    try { var u = Updater.Check(); Console.WriteLine(Updater.IsNewer(u) ? u.Tag + " is available: " + u.PageUrl : "Up to date (latest is " + u.Tag + ")."); return 0; }
                    catch (Exception e) { Console.Error.WriteLine("Couldn't check: " + Updater.Explain(e)); return 1; }
                }
                else if (a == "--list") { foreach (var p in Store.Load().Profiles) Console.WriteLine(p.Name); return 0; }
                else if (a == "--status") { foreach (var d in Displays.Live()) Console.WriteLine("{0} active={1} {2}x{3}@{4:F2} hdr={5} profile={6}", d.Name, d.Active, d.Width, d.Height, d.Hz, d.HdrOn, d.HdrProfile); return 0; }
                else if (a == "--audio-state" && i + 1 < args.Length) return AudioStateCommandLine(args[++i]);
            }

            if (apply != null) return ApplyFromCommandLine(apply, remember);

            // Started by an update: let the old version close first (it still holds the single-instance lock).
            if (updatedFrom > 0)
            {
                try { Process.GetProcessById(updatedFrom).WaitForExit(15000); } catch { }
                Updater.CleanUp();
            }

            string suffix = InstanceSuffix();
            string mutexName = MutexName + (Demo.On ? ".demo" : "") + suffix;
            string showEventName = ShowEventName + (Demo.On ? ".demo" : "") + suffix;
            bool first;
            var mutex = new Mutex(true, mutexName, out first);
            if (!first)
            {
                try { EventWaitHandle.OpenExisting(showEventName).Set(); } catch { }
                return 0;
            }
            var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);

            // Leave a trail in the log: a start line, why it closed, and any crash with its stack trace.
            // A start line with no "closed" line after it means the process was ended from outside.
            Log.Write("DisplaySwap v" + Version + " started (pid " + Process.GetCurrentProcess().Id + ")");
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Log.Write("CRASH: " + e.ExceptionObject + (e.IsTerminating ? " (closing)" : ""));
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
                Log.Write("Background error: " + e.Exception);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => Log.Write("CRASH (window): " + e.Exception);
            app.SessionEnding += (s, e) => Log.Write("Windows is " + (e.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "shutting down" : "signing out"));
            var ui = new MainUi(Store.Load(), tray && updatedFrom == 0);
            if (updatedFrom > 0) ui.Dispatcher.BeginInvoke(new Action(ui.ShowUpdated));
            var t = new Thread(() => {
                while (true) { showEvent.WaitOne(); ui.Dispatcher.BeginInvoke(new Action(ui.ShowFromTray)); }
            }) { IsBackground = true };
            t.Start();
            app.Run();
            Log.Write("DisplaySwap closed");
            GC.KeepAlive(mutex);
            return 0;
        }

        /// <summary>Optional DISPLAYSWAP_INSTANCE suffix for the single-instance mutex (testing aid).</summary>
        static string InstanceSuffix()
        {
            var inst = Environment.GetEnvironmentVariable("DISPLAYSWAP_INSTANCE");
            return string.IsNullOrEmpty(inst) ? "" : "." + inst;
        }

        static string JsonEsc(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string HexU4(uint? v) { return v.HasValue ? "\"0x" + v.Value.ToString("X") + "\"" : "null"; }

        /// <summary>--audio-state "endpoint id or name": one JSON line describing the output's audio format state.</summary>
        static int AudioStateCommandLine(string target)
        {
            try
            {
                var devs = Audio.PlaybackDevices(true);
                AudioDevice dev = devs.FirstOrDefault(d => string.Equals(d.Id, target, StringComparison.OrdinalIgnoreCase));
                if (dev == null) dev = devs.FirstOrDefault(d => string.Equals(d.Name, target, StringComparison.OrdinalIgnoreCase));
                if (dev == null) dev = devs.FirstOrDefault(d => string.Equals(Audio.BaseName(d.Name), Audio.BaseName(target), StringComparison.OrdinalIgnoreCase));
                if (dev == null) dev = devs.FirstOrDefault(d => d.Name != null && d.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
                if (dev == null) { Console.Error.WriteLine("No audio output matching '" + target + "'."); return 1; }
                var st = AudioFormat.Read(dev.Id);
                var layouts = AudioFormat.SupportedLayouts(dev.Id);
                var avail = AudioFormat.AvailableSpatial(dev.Id);
                var sb = new StringBuilder();
                sb.Append("{\"id\":\"").Append(JsonEsc(dev.Id)).Append("\"");
                sb.Append(",\"name\":\"").Append(JsonEsc(dev.Name)).Append("\"");
                sb.Append(",\"default\":").Append(dev.IsDefault ? "true" : "false");
                sb.Append(",\"active\":").Append(dev.Active ? "true" : "false");
                sb.Append(",\"format\":");
                if (st.Channels > 0 || st.Rate > 0 || st.FormatMask != 0)
                    sb.Append("{\"ch\":").Append(st.Channels).Append(",\"rate\":").Append(st.Rate)
                      .Append(",\"bits\":").Append(st.Bits).Append(",\"mask\":\"0x").Append(st.FormatMask.ToString("X")).Append("\"}");
                else sb.Append("null");
                sb.Append(",\"physicalSpeakers\":").Append(HexU4(st.PhysicalSpeakers));
                sb.Append(",\"fullRange\":").Append(HexU4(st.FullRange));
                sb.Append(",\"supportedLayouts\":[").Append(string.Join(",", layouts.Select(m => "\"0x" + m.ToString("X") + "\""))).Append("]");
                sb.Append(",\"spatialSupported\":").Append(st.SpatialSupported ? "true" : "false");
                sb.Append(",\"spatialActive\":").Append(st.ActiveSpatial == null ? "null" : "\"" + AudioFormat.NormalizeGuid(st.ActiveSpatial) + "\"");
                sb.Append(",\"availableSpatial\":[");
                for (int i = 0; i < avail.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append("{\"guid\":\"").Append(JsonEsc(avail[i].Guid)).Append("\",\"name\":\"").Append(JsonEsc(avail[i].Name)).Append("\"}");
                }
                sb.Append("]}");
                Console.WriteLine(sb.ToString());
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }

        /// <summary>--apply "Name" [--remember]. With --remember the current setup is saved first so
        /// --restore can bring it back (used by the Playnite extension around a game session).
        /// If a saved setup is already waiting (one game started from another), the older one is kept.</summary>
        static int ApplyFromCommandLine(string name, bool remember)
        {
            var store = Store.Load();
            var p = store.Find(name);
            if (p == null) { Log.Write("CLI: no profile named '" + name + "'"); Console.Error.WriteLine("No profile named '" + name + "'"); return 2; }
            if (remember)
            {
                var existing = Store.LoadSession();
                if (existing != null && !Session.IsStranded(existing)) Log.Write("CLI: keeping the setup saved earlier for --restore");
                else
                {
                    try { Store.SaveSnapshot(Switcher.CaptureCurrent("setup before switching", true)); Log.Write("CLI: saved current setup for --restore"); }
                    catch (Exception e) { Log.Write("CLI: could not save current setup: " + e.Message); }
                }
            }
            try { Switcher.Apply(p, Console.WriteLine, store.Settings); return 0; }
            catch (Exception e) { Log.Write("CLI: " + e.Message); Console.Error.WriteLine(e.Message); return 1; }
        }

        /// <summary>--restore: go back to the setup saved by --apply ... --remember.</summary>
        static int RestoreFromCommandLine()
        {
            var snap = Store.LoadSnapshot();
            if (snap == null) { Log.Write("CLI: --restore, nothing saved"); Console.WriteLine("Nothing to restore."); return 0; }
            try
            {
                Switcher.Apply(snap, Console.WriteLine, Store.Load().Settings);
                Store.DeleteSnapshot();
                return 0;
            }
            catch (Exception e) { Log.Write("CLI: restore failed: " + e.Message); Console.Error.WriteLine(e.Message); return 1; }
        }
    }

    public class MainUi
    {
        readonly Store store;
        readonly Window win;
        public Dispatcher Dispatcher { get { return win.Dispatcher; } }

        // named elements
        StackPanel profileList, displayRows; Canvas preview; TextBox nameBox; TextBlock detailSub, currentText, statusText;
        Ellipse statusDot; Button applyBtn, newBtn, updateBtn, deleteBtn, shortcutBtn; ComboBox hotkeyBox;
        FrameworkElement detail, emptyState; System.Windows.Controls.Primitives.Popup settingsPopup;
        CheckBox optStartup, optTray, optConfirm, optRefresh, optTvOn, optTvOff;
        TextBlock tvStatus, tvPairText; Button tvPairBtn, tvCustomBtn; bool pairing;
        DispatcherTimer strandedTimer; string strandedPromptedFor;
        Border mainPanel; WrapPanel bgSwatches;

        WF.NotifyIcon trayIcon;
        Profile selected;
        List<LiveDisplay> live = new List<LiveDisplay>();
        List<AudioDevice> audioDevs = new List<AudioDevice>();
        AudioDevice currentAudio;
        AudioFormatState currentFormatState;
        readonly Dictionary<string, AudioCaps> capsCache = new Dictionary<string, AudioCaps>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, AudioFormatState> stateCache = new Dictionary<string, AudioFormatState>(StringComparer.OrdinalIgnoreCase);
        ComboBox soundBox; TextBlock soundSub;
        Border soundCard; Grid soundGrid; TextBlock soundIcon; StackPanel soundLabelStack, channelsPanel, fullRangeRow;

        CheckBox channelToggle, spatialToggle;
        ComboBox channelBox, fullRangeBox, spatialBox; TextBlock audioConflictText;
        bool busy, reallyExit, suppressEvents;
        DispatcherTimer displayChangeTimer;
        HwndSource hwnd;
        readonly Dictionary<int, Profile> hotkeyIds = new Dictionary<int, Profile>();

        static readonly Brush SubBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3)));
        static readonly Brush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)));
        static readonly Brush HdrBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEB, 0xC6, 0x8A)));
        static readonly Brush GoodBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA8, 0xC8, 0xB7)));
        static readonly Brush BadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)));
        static Brush LineBrush { get { return Theme.Brush("2C313B"); } }
        static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xF0)));
        static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public MainUi(Store store, bool startInTray)
        {
            this.store = store;
            Theme.Apply(CurrentBackground());   // before the window loads, so it starts in the saved colour
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
            using (var r = new StreamReader(s))
                win = (Window)XamlReader.Parse(Theme.Prepare(r.ReadToEnd()));
            win.Icon = IconMaker.WpfIcon();
            F<Image>("BrandMark").Source = IconMaker.BrandImage();
            Bind();
            BuildTray();

            var helper = new WindowInteropHelper(win);
            helper.EnsureHandle();
            hwnd = HwndSource.FromHwnd(helper.Handle);
            hwnd.AddHook(WndProc);
            DarkTitleBar(helper.Handle);
            ApplyBackground();   // title bar colour needs the window handle

            displayChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            displayChangeTimer.Tick += (s, e) => { displayChangeTimer.Stop(); if (!busy) RefreshLive(); };

            // A game session whose launcher closed/crashed before switching back (checked shortly after start, then every 20 s).
            strandedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            strandedTimer.Tick += (s, e) => { strandedTimer.Interval = TimeSpan.FromSeconds(20); CheckStranded(); };
            strandedTimer.Start();

            win.Closing += (s, e) => {
                if (!reallyExit && store.Settings.CloseToTray) { e.Cancel = true; win.Hide(); }
                else Log.Write(reallyExit ? "Exit chosen (tray menu or update)" : "Window closed with the close button");
            };
            win.Closed += (s, e) => ExitApp();
            win.Activated += (s, e) => { if (!busy) RefreshLive(); };

            RegisterHotkeys();
            RefreshLive();
            var first = store.Profiles.FirstOrDefault(p => Demo.Select != null && p.Name == Demo.Select) ?? store.Profiles.FirstOrDefault();
            Select(first);
            if (!startInTray) win.Show();
            if (Demo.Tray)   // screenshot mode: open the tray menu by itself, near the top left of the screen
                win.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                    var wa = WF.Screen.PrimaryScreen.WorkingArea;
                    trayIcon.ContextMenuStrip.Show(wa.Left + 60, wa.Top + 60);
                }));
        }

        T F<T>(string name) where T : class { return (T)win.FindName(name); }

        void Bind()
        {
            profileList = F<StackPanel>("ProfileList"); displayRows = F<StackPanel>("DisplayRows");
            preview = F<Canvas>("Preview"); nameBox = F<TextBox>("NameBox"); detailSub = F<TextBlock>("DetailSub");
            currentText = F<TextBlock>("CurrentText"); statusText = F<TextBlock>("StatusText"); statusDot = F<Ellipse>("StatusDot");
            applyBtn = F<Button>("ApplyBtn"); newBtn = F<Button>("NewBtn"); updateBtn = F<Button>("UpdateBtn");
            deleteBtn = F<Button>("DeleteBtn"); shortcutBtn = F<Button>("ShortcutBtn"); hotkeyBox = F<ComboBox>("HotkeyBox");
            detail = F<FrameworkElement>("Detail"); emptyState = F<FrameworkElement>("EmptyState");
            settingsPopup = F<System.Windows.Controls.Primitives.Popup>("SettingsPopup");
            optStartup = F<CheckBox>("OptStartup"); optTray = F<CheckBox>("OptTray"); optConfirm = F<CheckBox>("OptConfirm"); optRefresh = F<CheckBox>("OptRefresh");
            optTvOn = F<CheckBox>("OptTvOn"); optTvOff = F<CheckBox>("OptTvOff"); tvStatus = F<TextBlock>("TvStatus"); tvPairText = F<TextBlock>("TvPairText");
            tvPairBtn = F<Button>("TvPairBtn");
            F<TextBlock>("VersionText").Text = "v" + Program.Version;
            tvPairBtn.Click += (s, e) => PairTv();
            tvCustomBtn = F<Button>("TvCustomBtn");
            tvCustomBtn.Click += (s, e) => SetupCustomTv();
            optTvOn.Click += (s, e) => { if (!suppressEvents) { store.Settings.TvTurnOn = optTvOn.IsChecked == true; Save(); } };
            optTvOff.Click += (s, e) => { if (!suppressEvents) { store.Settings.TvTurnOff = optTvOff.IsChecked == true; Save(); } };

            newBtn.Click += (s, e) => NewProfile();
            applyBtn.Click += (s, e) => { if (selected != null) ApplyProfile(selected); };
            updateBtn.Click += (s, e) => OverwriteSelected();
            deleteBtn.Click += (s, e) => DeleteSelected();
            shortcutBtn.Click += (s, e) => MakeShortcut();
            F<Button>("RefreshBtn").Click += (s, e) => { AudioFormat.RefreshSpatialCache(); capsCache.Clear(); stateCache.Clear(); RefreshLive(); SetStatus("Displays re-read.", null); };
            F<Button>("SettingsBtn").Click += (s, e) => {
                suppressEvents = true;
                optStartup.IsChecked = Startup.Enabled; optTray.IsChecked = store.Settings.CloseToTray; optConfirm.IsChecked = store.Settings.ConfirmAfterSwitch; optRefresh.IsChecked = store.Settings.RefreshHdr;
                UpdateTvUi();
                suppressEvents = false;
                settingsPopup.IsOpen = true;
            };
            F<Button>("LogBtn").Click += (s, e) => { if (File.Exists(Store.LogPath)) Process.Start("notepad.exe", "\"" + Store.LogPath + "\""); };
            F<Button>("OpenFolderBtn").Click += (s, e) => { Directory.CreateDirectory(Store.Dir); Process.Start("explorer.exe", "\"" + Store.Dir + "\""); };
            updateCheckBtn = F<Button>("UpdateCheckBtn"); updateCheckText = F<TextBlock>("UpdateCheckText"); updateStatus = F<TextBlock>("UpdateStatus");
            updateCheckBtn.Click += (s, e) => CheckOrInstallUpdate();
            optStartup.Click += (s, e) => { if (!suppressEvents) Startup.Enabled = optStartup.IsChecked == true; };
            optTray.Click += (s, e) => { if (!suppressEvents) { store.Settings.CloseToTray = optTray.IsChecked == true; Save(); } };
            optRefresh.Click += (s, e) => { if (!suppressEvents) { store.Settings.RefreshHdr = optRefresh.IsChecked == true; Save(); } };
            optConfirm.Click += (s, e) => { if (!suppressEvents) { store.Settings.ConfirmAfterSwitch = optConfirm.IsChecked == true; Save(); } };
            mainPanel = F<Border>("MainPanel"); bgSwatches = F<WrapPanel>("BgSwatches");
            FillBgSwatches(); ApplyBackground();

            nameBox.KeyDown += (s, e) => {
                if (e.Key == Key.Enter) { CommitName(); Keyboard.ClearFocus(); win.Focus(); }
                else if (e.Key == Key.Escape) { nameBox.Text = selected != null ? selected.Name : ""; Keyboard.ClearFocus(); }
            };
            nameBox.LostKeyboardFocus += (s, e) => CommitName();

            FillHotkeyBox("");
            // WPF scrolls the selected hotkey to the top of the list, hiding None and "Set your own..." above it.
            // Open at the top instead whenever the selected one is still visible from there.
            // The list stays invisible until it has been scrolled, so the jump never shows.
            hotkeyBox.DropDownOpened += (s, e) => {
                var popup = hotkeyBox.Template.FindName("PART_Popup", hotkeyBox) as System.Windows.Controls.Primitives.Popup;
                var list = popup == null ? null : popup.Child as UIElement;
                if (list != null) list.Opacity = 0;
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                    try
                    {
                        var item = hotkeyBox.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, hotkeyBox.SelectedIndex)) as FrameworkElement;
                        DependencyObject up = item;
                        while (up != null && !(up is ScrollViewer)) up = VisualTreeHelper.GetParent(up);
                        var sv = up as ScrollViewer;
                        if (item == null || sv == null) return;
                        // the list scrolls by item (viewport counted in items), or by pixels if item scrolling is off
                        double fromTop = sv.CanContentScroll ? hotkeyBox.SelectedIndex + 1 : item.ActualHeight * (hotkeyBox.SelectedIndex + 1);
                        if (fromTop <= sv.ViewportHeight) { sv.ScrollToTop(); sv.UpdateLayout(); }
                    }
                    finally { if (list != null) list.Opacity = 1; }
                }));
            };
            soundBox = F<ComboBox>("SoundBox"); soundSub = F<TextBlock>("SoundSub");
            soundBox.SelectionChanged += (s, e) => {
                if (suppressEvents || selected == null) return;
                var it = soundBox.SelectedItem as ComboBoxItem;
                var dev = it == null ? null : it.Tag as AudioDevice;
                if (soundBox.SelectedIndex <= 0) { selected.AudioId = null; selected.AudioName = null; }
                else if (dev != null) { selected.AudioId = dev.Id; selected.AudioName = dev.Name; }
                Save(); RenderList(); UpdateSoundSub(); UpdateAudioControls();
            };

            soundCard = F<Border>("SoundCard"); soundGrid = F<Grid>("SoundGrid"); soundIcon = F<TextBlock>("SoundIcon");
            soundLabelStack = F<StackPanel>("SoundLabelStack"); channelsPanel = F<StackPanel>("ChannelsPanel");
            fullRangeRow = F<StackPanel>("FullRangeRow");
            channelToggle = F<CheckBox>("ChannelToggle"); channelBox = F<ComboBox>("ChannelBox");
            fullRangeBox = F<ComboBox>("FullRangeBox");
            spatialToggle = F<CheckBox>("SpatialToggle"); spatialBox = F<ComboBox>("SpatialBox");
            audioConflictText = F<TextBlock>("AudioConflictText");
            soundCard.SizeChanged += (s, e) => LayoutSoundCard();
            channelToggle.Click += (s, e) => {
                if (suppressEvents || selected == null) return;
                bool on = channelToggle.IsChecked == true;
                selected.SetChannels = on;
                if (on && selected.ChannelMask == 0)
                {
                    var c = CapsForDevice(SelectedAudioDevice());
                    selected.ChannelMask = c != null && c.SupportedLayouts.Contains(0x3) ? 0x3u
                        : c != null && c.SupportedLayouts.Count > 0 ? c.SupportedLayouts[0] : 0x3u;
                }
                Save(); RenderList(); UpdateAudioControls();
            };
            channelBox.SelectionChanged += (s, e) => {
                if (suppressEvents || selected == null) return;
                var it = channelBox.SelectedItem as ComboBoxItem;
                if (it != null && it.Tag is uint)
                {
                    selected.ChannelMask = (uint)it.Tag;
                    Save(); RenderList(); UpdateAudioControls();
                }
            };
            fullRangeBox.SelectionChanged += (s, e) => {
                if (suppressEvents || selected == null) return;
                var it = fullRangeBox.SelectedItem as ComboBoxItem;
                if (it != null && it.Tag is int)
                {
                    AudioFormat.SetFullRangeOption(selected, (int)it.Tag);
                    Save(); RenderList(); UpdateAudioControls();
                }
            };
            spatialToggle.Click += (s, e) => {
                if (suppressEvents || selected == null) return;
                bool on = spatialToggle.IsChecked == true;
                selected.SetSpatial = on;
                if (on && string.IsNullOrEmpty(selected.SpatialFormat)) selected.SpatialFormat = AudioFormat.OffGuid;
                Save(); RenderList(); UpdateAudioControls();
            };
            spatialBox.SelectionChanged += (s, e) => {
                if (suppressEvents || selected == null) return;
                var it = spatialBox.SelectedItem as ComboBoxItem;
                if (it != null && it.Tag is string)
                {
                    selected.SpatialFormat = (string)it.Tag;
                    Save(); RenderList(); UpdateAudioControls();
                }
            };
            hotkeyBox.SelectionChanged += (s, e) => {
                if (suppressEvents || selected == null) return;
                if ((string)hotkeyBox.SelectedItem == SetOwnHotkey)
                {
                    // Open the dialog once the dropdown has closed. Our own hotkeys are off meanwhile, so pressing
                    // one of them in the dialog doesn't switch screens.
                    var prof = selected;
                    Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => {
                        UnregisterHotkeys();
                        var own = HotkeyDialog.Ask(prof.Name, win);
                        if (own != null) SetHotkey(prof, own);
                        else RegisterHotkeys();
                        if (selected == prof) { suppressEvents = true; FillHotkeyBox(prof.Hotkey); suppressEvents = false; }
                    }));
                    return;
                }
                var picked = hotkeyBox.SelectedItem as string;
                SetHotkey(selected, picked == null || picked == "None" ? "" : picked);
            };
        }

        // ---------------- background colour ----------------
        static readonly string DefaultBackground = "#000000";
        static readonly string[][] BackgroundPresets = {
            new[] { "#000000", "Black (default)" }, new[] { "#111318", "Slate" }, new[] { "#1A1A1A", "Charcoal" }, new[] { "#0D1424", "Navy" },
            new[] { "#160F22", "Purple" }, new[] { "#0C1A14", "Green" }, new[] { "#1E0E10", "Red" },
        };

        static bool TryParseColour(string hex, out Color c)
        {
            c = Colors.Black;
            if (string.IsNullOrEmpty(hex)) return false;
            hex = hex.Trim().TrimStart('#');
            uint v;
            if (hex.Length != 6 || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out v)) return false;
            c = Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
            return true;
        }

        Color CurrentBackground()
        {
            Color c;
            return TryParseColour(store.Settings.Background, out c) ? c : (Color)ColorConverter.ConvertFromString(DefaultBackground);
        }

        /// <summary>Window and title bar get the colour; the right-hand panel a slightly lighter shade of it.</summary>
        void ApplyBackground()
        {
            ShowBackground(CurrentBackground());
            FillBgSwatches();
        }

        /// <summary>Paints the window in a colour without saving it (also used for the live preview).</summary>
        void ShowBackground(Color c)
        {
            Theme.Apply(c);   // every surface in the app and its dialogs uses these shades
            if (profileList != null) { RenderList(); DrawPreviewAgain(); }   // the layout tiles are drawn with fixed brushes
            if (hwnd != null) { int caption = c.R | (c.G << 8) | (c.B << 16); DwmSetWindowAttribute(hwnd.Handle, 35, ref caption, 4); }
        }

        void SetBackground(string hex)
        {
            store.Settings.Background = hex.Equals(DefaultBackground, StringComparison.OrdinalIgnoreCase) ? null : hex.ToUpperInvariant();
            Save(); ApplyBackground();
        }

        void FillBgSwatches()
        {
            if (bgSwatches == null) return;
            bgSwatches.Children.Clear();
            var cur = CurrentBackground();
            bool presetPicked = false;
            foreach (var pr in BackgroundPresets)
            {
                Color c; TryParseColour(pr[0], out c);
                bool on = c == cur; presetPicked |= on;
                var hex = pr[0];
                bgSwatches.Children.Add(Swatch(new SolidColorBrush(SwatchColour(c)), pr[1], on, () => SetBackground(hex)));
            }
            // custom colour: shows the colour when it's not a preset, otherwise a "+"
            var custom = Swatch(presetPicked ? (Brush)Brushes.Transparent : new SolidColorBrush(SwatchColour(cur)),
                presetPicked ? "Your own colour" : "Your own colour (" + store.Settings.Background + ")", !presetPicked, PickCustomBackground);
            if (presetPicked) custom.Child = new TextBlock { Text = "+", Foreground = SubBrush, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) };
            bgSwatches.Children.Add(custom);
        }

        /// <summary>The backgrounds are all very dark (the text is light), so on screen they'd look alike: the swatch
        /// shows the same colour 4x brighter. Black stays black.</summary>
        static Color SwatchColour(Color c)
        {
            double h, s, v; ColourDialog.ToHsv(c, out h, out s, out v);
            return ColourDialog.FromHsv(h, s, Math.Min(1, v * 4));
        }

        Border Swatch(Brush fill, string tip, bool selectedNow, Action pick)
        {
            var b = new Border {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = fill, Margin = new Thickness(0, 0, 6, 0),
                BorderThickness = new Thickness(2), BorderBrush = AccentBrush, Cursor = Cursors.Hand, ToolTip = tip,
            };
            if (!selectedNow) b.SetResourceReference(Border.BorderBrushProperty, "S4A505C");
            b.MouseLeftButtonUp += (s, e) => pick();
            return b;
        }

        void PickCustomBackground()
        {
            settingsPopup.IsOpen = false;
            var picked = ColourDialog.Ask(CurrentBackground(), win, ShowBackground);   // the window previews it while you pick
            if (picked == null) { ApplyBackground(); return; }                          // cancelled: back to the saved colour
            var c = picked.Value;
            SetBackground(string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B));
            SetStatus("Background colour changed.", true);
        }

        static readonly string SetOwnHotkey = "Set your own…";

        static IEnumerable<string> HotkeyPresets()
        {
            for (int i = 1; i <= 9; i++) yield return "Ctrl+Alt+" + i;
            for (int i = 1; i <= 12; i++) yield return "Ctrl+Alt+F" + i;
        }

        /// <summary>None, "Set your own...", the profile's own hotkey if it isn't a preset, then the presets.</summary>
        void FillHotkeyBox(string current)
        {
            hotkeyBox.Items.Clear();
            hotkeyBox.Items.Add("None");
            hotkeyBox.Items.Add(SetOwnHotkey);
            var presets = HotkeyPresets().ToList();
            if (!string.IsNullOrEmpty(current) && !presets.Contains(current)) hotkeyBox.Items.Add(current);
            foreach (var hk in presets) hotkeyBox.Items.Add(hk);
            hotkeyBox.SelectedItem = string.IsNullOrEmpty(current) ? "None" : current;
            if (hotkeyBox.SelectedIndex < 0) hotkeyBox.SelectedItem = "None";
        }

        void SetHotkey(Profile p, string hk)
        {
            if (hk != "") foreach (var o in store.Profiles) if (o != p && o.Hotkey == hk) o.Hotkey = "";
            p.Hotkey = hk;
            Save(); RegisterHotkeys(); RenderList();
        }

        // ---------------- state ----------------
        void Save()
        {
            try { store.Save(); } catch (Exception e) { SetStatus("Could not save profiles: " + e.Message, false); }
            RebuildTrayMenu();
        }

        void RefreshLive()
        {
            try { live = Displays.Live(); }
            catch (Exception e) { SetStatus(e.Message, false); return; }
            ReadAudio();
            try { currentFormatState = currentAudio != null ? AudioFormat.Read(currentAudio.Id) : null; }
            catch { currentFormatState = null; }
            if (currentAudio != null && currentAudio.Active) CapsForDevice(currentAudio);   // remembered for when it's off
            SyncHdrSupport();
            var act = live.Where(d => d.Active).OrderBy(d => d.X).ToList();
            currentText.Text = act.Count == 0 ? "No active screens" :
                "Now: " + string.Join("   ·   ", act.Select(d =>
                    d.Name + " " + d.Width + "×" + d.Height + " " + Math.Round(d.Hz) + " Hz" +
                    (d.HdrSupported ? (d.HdrOn ? ", HDR on" : ", HDR off") : "") +
                    (d.HdrOn && !string.IsNullOrEmpty(d.HdrProfile) ? " (" + System.IO.Path.GetFileNameWithoutExtension(d.HdrProfile) + ")" : "")))
                + (currentAudio != null ? "   ·   Sound: " + ShortAudio(currentAudio.Name) : "");
            RenderList();
            RenderDetail();
            UpdateTrayTooltip();
        }

        void ReadAudio()
        {
            try {
                // Absent devices: only keep screens' own HDMI/DP audio (e.g. the TV while it's off), not old junk.
                var screens = live.Select(d => d.Name).Where(n => !string.IsNullOrEmpty(n)).ToList();
                audioDevs = Audio.PlaybackDevices(true)
                    .Where(d => d.Present || screens.Any(n => Audio.BaseName(d.Name).StartsWith(n + " (", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                currentAudio = audioDevs.FirstOrDefault(d => d.IsDefault);
            }
            catch { audioDevs = new List<AudioDevice>(); currentAudio = null; }
        }

        /// <summary>"Living Room TV (NVIDIA High Definition Audio)" -> "Living Room TV"; other names stay whole.</summary>
        static string ShortAudio(string n)
        {
            n = Audio.BaseName(n);
            int i = n.LastIndexOf(" (", StringComparison.Ordinal);
            if (i > 0 && n.IndexOf("High Definition Audio", i, StringComparison.OrdinalIgnoreCase) > 0) return n.Substring(0, i);
            return n;
        }

        /// <summary>Correct saved "HDR supported" flags from what Windows reports for screens that are on now
        /// (a capture taken while a screen is still starting up can get it wrong).</summary>
        void SyncHdrSupport()
        {
            bool changed = false;
            foreach (var p in store.Profiles)
            {
                if (p.Displays == null) continue;
                foreach (var s in p.Displays)
                {
                    var d = live.FirstOrDefault(x => x.Active && Switcher.Same(x.DevicePath, s.DevicePath));
                    if (d == null) continue;
                    // Remember which refresh rates the screen offers at this profile's resolution (for the picker
                    // while the screen is off). SafeRates leaves out a list that may be another screen's.
                    if (d.Width == s.Width && d.Height == s.Height)
                    {
                        var rates = Switcher.SafeRates(d);
                        if (rates.Count > 0 && (s.Rates == null || !rates.SequenceEqual(s.Rates))) { s.Rates = rates; changed = true; }
                    }
                    if (d.HdrSupported == s.HdrSupported) continue;
                    s.HdrSupported = d.HdrSupported;
                    if (!d.HdrSupported) { s.Hdr = "keep"; s.Profile = null; }
                    else if (s.Hdr == "keep" || string.IsNullOrEmpty(s.Hdr)) s.Hdr = d.HdrOn ? "on" : "off";
                    changed = true;
                }
            }
            if (changed) Save();
        }

        Profile ActiveProfile()
        {
            return store.Profiles.FirstOrDefault(p => { try { return Switcher.FullyMatches(p, live, currentAudio, currentFormatState); } catch { return false; } });
        }

        void Select(Profile p)
        {
            selected = p;
            RenderList();
            RenderDetail();
        }

        // The rail and the editor both read the saved profile. Highlighting an item only selects it;
        // Active belongs to the profile that matches Windows, not the last item the user clicked.
        static readonly FontFamily OSDMono = new FontFamily("Consolas");

        static TextBlock Caption(string label, Brush brush, double size)
        {
            return new TextBlock { Text = label, Foreground = brush, FontSize = size,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        }

        string ProfileReadout(Profile p)
        {
            if (p == null) return "";
            var screens = p.Displays;
            int n = screens == null ? 0 : screens.Count;
            var bits = new List<string> { n + (n == 1 ? " display" : " displays") };
            var primary = screens == null ? null : screens.FirstOrDefault(d => d.X == 0 && d.Y == 0);
            if (primary == null && n == 1) primary = screens[0];
            if (primary != null)
            {
                string res = primary.Width == 3840 && primary.Height == 2160 ? "4K"
                    : primary.Width == 7680 && primary.Height == 4320 ? "8K"
                    : primary.Width > 0 && primary.Height > 0 ? primary.Width + "\u00D7" + primary.Height : "";
                int hz = ShownRate(primary, live.FirstOrDefault(d => Switcher.Same(d.DevicePath, primary.DevicePath)));
                var spec = new List<string>();
                if (res.Length > 0) spec.Add(res);
                if (hz > 0) spec.Add(hz + " Hz");
                if (primary.HdrSupported && primary.Hdr == "on") spec.Add("HDR");
                else if (primary.HdrSupported && primary.Hdr == "off") spec.Add("HDR off");
                if (spec.Count > 0) bits.Add((n > 1 ? "Main: " : "") + string.Join(" \u00B7 ", spec));
            }
            if (!string.IsNullOrWhiteSpace(p.AudioName)) bits.Add(ShortAudio(p.AudioName));
            return string.Join("   /   ", bits);
        }

        void RenderList()
        {
            var oldFocus = profileList.IsKeyboardFocusWithin ? Keyboard.FocusedElement as Button : null;
            string focusId = oldFocus == null ? null : System.Windows.Automation.AutomationProperties.GetAutomationId(oldFocus);
            var focusProfile = oldFocus == null ? null : oldFocus.Tag as Profile;
            profileList.Children.Clear();
            var active = ActiveProfile();
            F<TextBlock>("ProfileCount").Text = store.Profiles.Count.ToString("00");
            newBtn.Style = (Style)win.FindResource(store.Profiles.Count == 0 ? "AccentBtn" : "Btn");
            if (selected != null)
            {
                F<TextBlock>("DetailIndex").Text = "PROFILE  /  " + (store.Profiles.IndexOf(selected) + 1).ToString("00");
                F<TextBlock>("DetailActive").Visibility = active == selected ? Visibility.Visible : Visibility.Collapsed;
                detailSub.Text = ProfileReadout(selected);
            }
            int ordinal = 0;
            Button focusTarget = null;
            foreach (var p in store.Profiles)
            {
                var prof = p;
                bool chosen = p == selected, running = p == active;
                string names = p.Displays == null ? "" : string.Join(" + ", p.Displays.Select(d => d.Name));
                var shell = new Border { Margin = new Thickness(0, 1, 0, 1), CornerRadius = new CornerRadius(4) };
                shell.SetResourceReference(Border.BackgroundProperty, chosen ? "S181B21" : "S111318");
                shell.MouseEnter += (s, e) => { if (prof != selected) shell.SetResourceReference(Border.BackgroundProperty, "S181B21"); };
                shell.MouseLeave += (s, e) => { if (prof != selected) shell.SetResourceReference(Border.BackgroundProperty, "S111318"); };
                var grid = new Grid { MinHeight = 64 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45) });
                var select = new Button { Style = (Style)win.FindResource("RailBtn"), Tag = prof, ToolTip = names,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5, 2, 5) };
                System.Windows.Automation.AutomationProperties.SetName(select, "Select " + p.Name + (running ? ", active" : ""));
                System.Windows.Automation.AutomationProperties.SetAutomationId(select, "SelectProfile");
                select.Click += (s, e) => { if (prof != selected) Select(prof); };
                var content = new Grid();
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var number = Caption((++ordinal).ToString("00"), chosen || running ? AccentBrush : SubBrush, 11);
                number.FontFamily = OSDMono; number.VerticalAlignment = VerticalAlignment.Top; number.Margin = new Thickness(0, 3, 0, 0);
                content.Children.Add(number);
                var label = new StackPanel();
                var title = Caption(p.Name, TextBrush, 15); title.FontWeight = FontWeights.SemiBold;
                label.Children.Add(title);
                var displays = Caption(names, SubBrush, 11.5); displays.Margin = new Thickness(0, 2, 0, 0);
                label.Children.Add(displays);
                var meta = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                if (running) {
                    var state = Caption("Active", AccentBrush, 11); state.FontWeight = FontWeights.SemiBold;
                    state.Margin = new Thickness(0, 0, 9, 0); DockPanel.SetDock(state, Dock.Left); meta.Children.Add(state);
                }
                var tags = new List<string>();
                if (p.Displays != null && p.Displays.Any(d => d.Hdr == "on" && d.HdrSupported)) tags.Add("HDR");
                if (!string.IsNullOrEmpty(p.Hotkey)) tags.Add(p.Hotkey);
                if (tags.Count > 0) meta.Children.Add(Caption(string.Join("  \u00B7  ", tags), SubBrush, 11));
                if (meta.Children.Count > 0) label.Children.Add(meta);
                Grid.SetColumn(label, 1); content.Children.Add(label);
                select.Content = content; grid.Children.Add(select);
                var arrow = new System.Windows.Shapes.Path { Data = Geometry.Parse("M 2,1 L 9,5.5 L 2,10 Z"), Stroke = chosen ? AccentBrush : SubBrush, StrokeThickness = 1.2,
                    StrokeLineJoin = PenLineJoin.Round, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center };
                var quick = new Button { Style = (Style)win.FindResource("GhostBtn"), Tag = prof, Padding = new Thickness(5, 5, 5, 5),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0), ToolTip = "Switch to " + p.Name, IsEnabled = !busy, Content = arrow };
                System.Windows.Automation.AutomationProperties.SetName(quick, "Switch to " + p.Name);
                System.Windows.Automation.AutomationProperties.SetAutomationId(quick, "SwitchProfile");
                quick.Click += (s, e) => { ApplyProfile(prof); e.Handled = true; };
                var tools = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                var miniature = new Canvas { Width = 37, Height = 22, IsHitTestVisible = false, ClipToBounds = true };
                DrawLayout(miniature, prof, true);
                tools.Children.Add(miniature); tools.Children.Add(quick);
                Grid.SetColumn(tools, 1); grid.Children.Add(tools);
                if (running) grid.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 2,
                    Background = AccentBrush, Margin = new Thickness(0, 9, 0, 9), IsHitTestVisible = false });
                if (focusProfile == p) focusTarget = focusId == "SwitchProfile" ? quick : select;
                shell.Child = grid; profileList.Children.Add(shell);
            }
            if (focusTarget != null && focusTarget.IsEnabled) focusTarget.Focus();
        }

        // ---------------- detail ----------------
        void RenderDetail()
        {
            bool has = selected != null;
            detail.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            emptyState.Visibility = store.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!has) return;

            suppressEvents = true;
            if (!nameBox.IsKeyboardFocused) nameBox.Text = selected.Name;
            FillHotkeyBox(selected.Hotkey);
            suppressEvents = false;

            // Refresh the saved readout alongside the active-state label in RenderList.
            applyBtn.IsEnabled = !busy; updateBtn.IsEnabled = !busy; newBtn.IsEnabled = !busy;

            preview.Children.Clear();
            preview.Width = double.NaN;
            preview.SizeChanged -= PreviewSized; preview.SizeChanged += PreviewSized;
            if (preview.ActualWidth > 0) DrawLayout(preview, selected, false);

            displayRows.Children.Clear();
            if (selected.Displays == null) return;
            var profiles = Displays.InstalledProfiles();
            foreach (var s in selected.Displays) displayRows.Children.Add(DisplayRow(s, profiles));
            FillSoundBox();
        }

        void FillSoundBox()
        {
            suppressEvents = true;
            soundBox.Items.Clear();
            soundBox.Items.Add(new ComboBoxItem { Content = "Don't change" });
            int sel = 0;
            AudioDevice saved = string.IsNullOrEmpty(selected.AudioName) ? null : Audio.Find(audioDevs, selected.AudioId, selected.AudioName);
            foreach (var d in audioDevs)
            {
                var label = ShortAudio(d.Name) + (d.Active ? "" : d.Present ? "  (unplugged)" : "  (when its screen is on)");
                soundBox.Items.Add(new ComboBoxItem { Content = label, Tag = d, ToolTip = d.Name, ContentTemplate = (DataTemplate)win.FindResource("TrimText") });
                if (saved != null && d == saved) sel = soundBox.Items.Count - 1;
            }
            if (!string.IsNullOrEmpty(selected.AudioName) && saved == null)
            {
                soundBox.Items.Add(new ComboBoxItem { Content = ShortAudio(selected.AudioName) + "  (not found)", ToolTip = selected.AudioName, ContentTemplate = (DataTemplate)win.FindResource("TrimText"),
                    Tag = new AudioDevice { Id = selected.AudioId, Name = selected.AudioName } });
                sel = soundBox.Items.Count - 1;
            }
            soundBox.SelectedIndex = sel;
            suppressEvents = false;
            UpdateSoundSub();
            UpdateAudioControls();
        }

        void UpdateSoundSub()
        {
            soundSub.Text = string.IsNullOrEmpty(selected.AudioName)
                ? "Leaves the Windows sound output as it is"
                : "Set as the Windows default (games, media and calls) when switching";
        }

        AudioDevice SelectedAudioDevice()
        {
            if (selected == null || string.IsNullOrEmpty(selected.AudioName)) return null;
            var it = soundBox.SelectedItem as ComboBoxItem;
            var dev = it == null ? null : it.Tag as AudioDevice;
            if (dev != null) return dev;
            return new AudioDevice { Id = selected.AudioId, Name = selected.AudioName };
        }

        ComboBoxItem AudioOption(string text, object tag)
        {
            return new ComboBoxItem {
                Content = text, ContentTemplate = (System.Windows.DataTemplate)win.FindResource("TrimText"),
                Tag = tag, ToolTip = text
            };
        }

        public class ChannelOptionContent
        {
            public string Name { get; set; }
            public ImageSource Diagram { get; set; }
        }

        Brush ResourceBrush(string key, Brush fallback)
        {
            var b = win == null ? null : win.FindResource(key) as Brush;
            return b ?? fallback;
        }

        // Speaker layout icon: the room from above, 30x24 units. Screen at the top, you in the middle,
        // and only the layout's speakers, each turned to face you. The subwoofer is a bigger box with a cone.
        const double IconLx = 15, IconLy = 13.2;   // where you sit

        ImageSource BuildSpeakerDiagram(uint mask)
        {
            Brush accent = ResourceBrush("Accent", AccentBrush);
            Brush sub = ResourceBrush("Sub", SubBrush);
            Brush card = ResourceBrush("Card", Brushes.Black);
            var g = new DrawingGroup();
            g.Children.Add(new GeometryDrawing { Brush = Brushes.Transparent, Geometry = new RectangleGeometry(new Rect(0, 0, 30, 24)) });

            // Screen.
            g.Children.Add(new GeometryDrawing { Brush = sub, Geometry = new RectangleGeometry(new Rect(8, 0.4, 14, 1.6), 0.8, 0.8) });

            // You: shoulders, then head.
            var shoulders = new DrawingGroup { Opacity = 0.55 };
            shoulders.Children.Add(new GeometryDrawing { Brush = sub, Geometry = new EllipseGeometry(new Point(IconLx, IconLy + 1.9), 4.2, 1.9) });
            g.Children.Add(shoulders);
            g.Children.Add(new GeometryDrawing { Brush = sub, Geometry = new EllipseGeometry(new Point(IconLx, IconLy), 2.0, 2.0) });

            Action<uint, double, double> speaker = (bit, x, y) => { if ((mask & bit) != 0) g.Children.Add(IconSpeaker(x, y, accent)); };
            speaker(0x1, 4.6, 4.8);      // front left
            speaker(0x2, 25.4, 4.8);     // front right
            speaker(0x4, 15, 5.0);       // centre
            speaker(0x40, 9.8, 4.6);     // front left-of-centre
            speaker(0x80, 20.2, 4.6);    // front right-of-centre
            speaker(0x200, 2.6, 13.2);   // side left
            speaker(0x400, 27.4, 13.2);  // side right
            speaker(0x10, 5.2, 21.0);    // back left
            speaker(0x20, 24.8, 21.0);   // back right
            speaker(0x100, 15, 21.6);    // back centre
            if ((mask & 0x8) != 0)       // subwoofer
            {
                g.Children.Add(new GeometryDrawing { Brush = accent, Geometry = new RectangleGeometry(new Rect(21.2 - 2.4, 8.6 - 2.4, 4.8, 4.8), 1.0, 1.0) });
                g.Children.Add(new GeometryDrawing { Brush = card, Geometry = new EllipseGeometry(new Point(21.2, 8.6), 1.35, 1.35) });
            }

            g.Freeze();
            var img = new DrawingImage(g);
            img.Freeze();
            return img;
        }

        // A speaker box seen from above, its front turned towards you.
        static Drawing IconSpeaker(double x, double y, Brush fill)
        {
            double angle = Math.Atan2(IconLy - y, IconLx - x) * 180 / Math.PI - 90;
            var d = new DrawingGroup();
            var t = new TransformGroup();
            t.Children.Add(new RotateTransform(angle));
            t.Children.Add(new TranslateTransform(x, y));
            d.Transform = t;
            d.Children.Add(new GeometryDrawing { Brush = fill, Geometry = new RectangleGeometry(new Rect(-2.3, -1.7, 4.6, 3.4), 0.9, 0.9) });
            return d;
        }

        static string ChannelTooltip(uint mask)
        {
            string name = AudioFormat.LayoutName(mask);
            var names = AudioFormat.SpeakerNames(mask);
            return names.Count == 0 ? name : name + ": " + string.Join(", ", names);
        }

        ComboBoxItem ChannelOption(string text, uint mask)
        {
            var item = new ComboBoxItem {
                Content = new ChannelOptionContent { Name = text, Diagram = BuildSpeakerDiagram(mask) },
                ContentTemplate = (System.Windows.DataTemplate)win.FindResource("ChannelOption"),
                Tag = mask, ToolTip = ChannelTooltip(mask)
            };
            System.Windows.Automation.AutomationProperties.SetName(item, text);
            return item;
        }

        void SyncAudioOptionTooltips()
        {
            foreach (var box in new[] { channelBox, spatialBox, soundBox })
            {
                if (box == null) continue;
                var it = box.SelectedItem as ComboBoxItem;
                box.ToolTip = it == null ? null : it.ToolTip;
            }
        }

        AudioCaps CapsForDevice(AudioDevice dev)
        {
            if (dev == null) return null;
            if (!dev.Active) return KnownCaps(dev);
            string key = dev.Id ?? "";
            AudioCaps c;
            if (capsCache.TryGetValue(key, out c)) return c;
            try { c = AudioFormat.CapsFor(dev.Id); } catch { c = new AudioCaps(); }
            capsCache[key] = c;
            RememberCaps(dev, c);
            return c;
        }

        KnownAudioOutput FindKnown(AudioDevice dev)
        {
            var list = store.Settings.KnownAudio;
            if (list == null || dev == null) return null;
            return list.FirstOrDefault(k => string.Equals(k.Id, dev.Id, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(k => !string.IsNullOrEmpty(dev.Name) &&
                       string.Equals(Audio.BaseName(k.Name), Audio.BaseName(dev.Name), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>What an output that is off now supported the last time it was on (null if never seen on).</summary>
        AudioCaps KnownCaps(AudioDevice dev)
        {
            var k = FindKnown(dev);
            if (k == null || k.Layouts == null || k.Layouts.Count == 0) return null;
            var c = new AudioCaps { FromMemory = true };
            c.SupportedLayouts.AddRange(k.Layouts.Where(m => { var l = AudioFormat.FindLayout(m); return l == null || !l.Hidden; }));
            if (k.Spatial != null) c.AvailableSpatial.AddRange(k.Spatial);
            if (!c.AvailableSpatial.Any(m => AudioFormat.NormalizeGuid(m.Guid) == AudioFormat.OffGuid))
                c.AvailableSpatial.Insert(0, new SpatialMode { Guid = AudioFormat.OffGuid, Name = "Off" });
            c.SpatialSupported = c.AvailableSpatial.Count > 1;
            return c;
        }

        /// <summary>Save what a working output supports, so its options stay editable while it is off.</summary>
        void RememberCaps(AudioDevice dev, AudioCaps c)
        {
            if (Demo.On || dev == null || c == null || c.FromMemory || !string.IsNullOrEmpty(c.LayoutCheckError) || c.SupportedLayouts.Count == 0) return;
            var layouts = c.SupportedLayouts.ToList();
            var spatial = c.AvailableSpatial.Select(m => new SpatialMode { Guid = m.Guid, Name = m.Name }).ToList();
            var k = FindKnown(dev);
            if (k != null && string.Equals(k.Id, dev.Id, StringComparison.OrdinalIgnoreCase) && k.Name == dev.Name &&
                k.Layouts != null && k.Layouts.SequenceEqual(layouts) &&
                k.Spatial != null && k.Spatial.Select(m => m.Guid).SequenceEqual(spatial.Select(m => m.Guid))) return;
            if (store.Settings.KnownAudio == null) store.Settings.KnownAudio = new List<KnownAudioOutput>();
            if (k == null) { k = new KnownAudioOutput(); store.Settings.KnownAudio.Add(k); }
            k.Id = dev.Id; k.Name = dev.Name; k.Layouts = layouts; k.Spatial = spatial;
            try { store.Save(); } catch { }
        }

        AudioFormatState StateForDevice(AudioDevice dev)
        {
            if (dev == null || !dev.Active) return null;
            if (currentAudio != null && string.Equals(currentAudio.Id, dev.Id, StringComparison.OrdinalIgnoreCase) && currentFormatState != null)
                return currentFormatState;
            string key = dev.Id ?? "";
            AudioFormatState st;
            if (stateCache.TryGetValue(key, out st)) return st;
            try { st = AudioFormat.Read(dev.Id); } catch { st = null; }
            stateCache[key] = st;
            return st;
        }

        uint LayoutForFullRangeUi()
        {
            if (selected == null) return 0x3;
            if (selected.ChannelMask != 0) return selected.ChannelMask;
            var st = StateForDevice(SelectedAudioDevice());
            if (st != null && st.Ok && st.FormatMask != 0) return st.FormatMask;
            return 0x3;
        }

        void LayoutSoundCard()
        {
            if (soundCard == null || soundIcon == null || soundLabelStack == null || channelsPanel == null ||
                soundBox == null || spatialToggle == null || spatialBox == null || audioConflictText == null) return;
            bool narrow = soundCard.ActualWidth < 530;
            Grid.SetRow(soundIcon, 0); Grid.SetColumn(soundIcon, 0); Grid.SetRowSpan(soundIcon, 1);
            Grid.SetRow(soundLabelStack, 0); Grid.SetColumn(soundLabelStack, 1); Grid.SetColumnSpan(soundLabelStack, narrow ? 3 : 1);
            Grid.SetRow(soundBox, narrow ? 1 : 0); Grid.SetColumn(soundBox, narrow ? 1 : 2); Grid.SetColumnSpan(soundBox, narrow ? 3 : 2);
            soundBox.Width = narrow ? 250 : 236; soundBox.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            soundBox.Margin = new Thickness(0, narrow ? 5 : 0, 0, 0);
            int options = narrow ? 2 : 1;
            Grid.SetRow(channelsPanel, options); Grid.SetColumn(channelsPanel, 1); Grid.SetColumnSpan(channelsPanel, narrow ? 3 : 1);
            channelsPanel.Width = 176; channelsPanel.HorizontalAlignment = HorizontalAlignment.Left; channelsPanel.VerticalAlignment = VerticalAlignment.Top;
            channelsPanel.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(spatialToggle, narrow ? options + 1 : options); Grid.SetColumn(spatialToggle, narrow ? 1 : 2);
            Grid.SetColumnSpan(spatialToggle, narrow ? 3 : 2); spatialToggle.HorizontalAlignment = HorizontalAlignment.Left;
            spatialToggle.VerticalAlignment = VerticalAlignment.Top; spatialToggle.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(spatialBox, narrow ? options + 2 : options); Grid.SetColumn(spatialBox, narrow ? 1 : 2);
            Grid.SetColumnSpan(spatialBox, narrow ? 3 : 2); spatialBox.HorizontalAlignment = HorizontalAlignment.Left;
            spatialBox.VerticalAlignment = VerticalAlignment.Top; spatialBox.Width = 230;
            spatialBox.Margin = new Thickness(0, narrow ? 4 : 31, 0, 0);
            Grid.SetRow(audioConflictText, 5); Grid.SetColumn(audioConflictText, 0); Grid.SetColumnSpan(audioConflictText, 4);
        }

        void UpdateAudioControls()
        {
            if (selected == null || soundBox == null || channelToggle == null) return;
            suppressEvents = true;
            try
            {
                var dev = SelectedAudioDevice();
                bool hasOutput = !string.IsNullOrEmpty(selected.AudioName);
                var caps = CapsForDevice(dev);
                uint savedLayout = selected.ChannelMask;
                string savedSpatial = AudioFormat.NormalizeGuid(selected.SpatialFormat) ?? AudioFormat.OffGuid;

                channelToggle.IsChecked = selected.SetChannels;
                spatialToggle.IsChecked = selected.SetSpatial;
                channelToggle.IsEnabled = hasOutput;
                spatialToggle.IsEnabled = hasOutput;

                // Layout dropdown.
                channelBox.Items.Clear();
                if (hasOutput)
                {
                    if (caps != null)
                    {
                        foreach (uint m in caps.SupportedLayouts)
                            channelBox.Items.Add(ChannelOption(AudioFormat.LayoutName(m), m));
                        if (savedLayout != 0 && !caps.SupportedLayouts.Contains(savedLayout))
                            channelBox.Items.Add(ChannelOption(AudioFormat.LayoutName(savedLayout) + " — unavailable", savedLayout));
                        if (channelBox.Items.Count == 0)
                            channelBox.Items.Add(ChannelOption(AudioFormat.LayoutName(savedLayout == 0 ? 0x3u : savedLayout) + " — unavailable", savedLayout == 0 ? 0x3u : savedLayout));
                    }
                    else
                    {
                        uint show = savedLayout == 0 ? 0x3u : savedLayout;
                        channelBox.Items.Add(ChannelOption(AudioFormat.LayoutName(show) + " (turn this output on once to see its options)", show));
                    }
                    int sel = 0;
                    for (int i = 0; i < channelBox.Items.Count; i++)
                    {
                        var ci = channelBox.Items[i] as ComboBoxItem;
                        if (ci != null && ci.Tag is uint && (uint)ci.Tag == savedLayout) { sel = i; break; }
                    }
                    channelBox.SelectedIndex = sel;
                    channelBox.IsEnabled = caps != null && selected.SetChannels;
                }
                else
                {
                    uint show = savedLayout == 0 ? 0x3u : savedLayout;
                    channelBox.Items.Add(ChannelOption(AudioFormat.LayoutName(show) + " (no sound output)", show));
                    channelBox.SelectedIndex = 0;
                    channelBox.IsEnabled = false;
                }
                channelBox.Visibility = selected.SetChannels ? Visibility.Visible : Visibility.Collapsed;
                fullRangeRow.Visibility = selected.SetChannels ? Visibility.Visible : Visibility.Collapsed;

                // Full-range speakers dropdown: Keep, None, then "All speakers" (no surround) or "Front only" + "All (front and surround)".
                uint layoutForFr = LayoutForFullRangeUi();
                fullRangeBox.Items.Clear();
                fullRangeBox.Items.Add(new ComboBoxItem { Content = "Keep Windows setting", Tag = AudioFormat.FullRangeKeep });
                fullRangeBox.Items.Add(new ComboBoxItem { Content = "None", Tag = AudioFormat.FullRangeNone });
                // Windows only offers full-range for front and surround speakers, so without surround "front" is all of them.
                bool frHasSurround = AudioFormat.HasSurroundFullRange(layoutForFr);
                fullRangeBox.Items.Add(new ComboBoxItem { Content = frHasSurround ? "Front only" : "All speakers", Tag = AudioFormat.FullRangeFrontOnly });
                if (frHasSurround)
                    fullRangeBox.Items.Add(new ComboBoxItem { Content = "All (front and surround)", Tag = AudioFormat.FullRangeFrontAndSurround });
                int frOption = AudioFormat.FullRangeOption(selected, layoutForFr);
                int frIndex = 0;
                for (int i = 0; i < fullRangeBox.Items.Count; i++)
                {
                    var fi = fullRangeBox.Items[i] as ComboBoxItem;
                    if (fi != null && fi.Tag is int && (int)fi.Tag == frOption) { frIndex = i; break; }
                }
                fullRangeBox.SelectedIndex = frIndex;
                fullRangeBox.IsEnabled = hasOutput && selected.SetChannels;

                // Spatial audio dropdown.
                spatialBox.Items.Clear();
                if (hasOutput)
                {
                    if (caps != null)
                    {
                        foreach (var m in caps.AvailableSpatial)
                        {
                            string g = AudioFormat.NormalizeGuid(m.Guid) ?? m.Guid;
                            if (spatialBox.Items.Cast<ComboBoxItem>().Any(x => (string)x.Tag == g)) continue;
                            spatialBox.Items.Add(AudioOption(g == AudioFormat.OffGuid ? "Off" : m.Name, g));
                        }
                        if (!spatialBox.Items.Cast<ComboBoxItem>().Any(x => (string)x.Tag == AudioFormat.OffGuid))
                            spatialBox.Items.Insert(0, AudioOption("Off", AudioFormat.OffGuid));
                        if (savedSpatial != AudioFormat.OffGuid && !spatialBox.Items.Cast<ComboBoxItem>().Any(x => (string)x.Tag == savedSpatial))
                            spatialBox.Items.Add(AudioOption(AudioFormat.SpatialName(savedSpatial) + " — unavailable", savedSpatial));
                    }
                    else
                    {
                        string name = savedSpatial == AudioFormat.OffGuid ? "Off" : AudioFormat.SpatialName(savedSpatial);
                        spatialBox.Items.Add(AudioOption(name + " (turn this output on once to see its options)", savedSpatial));
                    }
                    int selS = 0;
                    for (int i = 0; i < spatialBox.Items.Count; i++)
                    {
                        var ci = spatialBox.Items[i] as ComboBoxItem;
                        if (ci != null && (string)ci.Tag == savedSpatial) { selS = i; break; }
                    }
                    spatialBox.SelectedIndex = selS;
                    spatialBox.IsEnabled = caps != null && selected.SetSpatial;
                }
                else
                {
                    string name = savedSpatial == AudioFormat.OffGuid ? "Off" : AudioFormat.SpatialName(savedSpatial);
                    spatialBox.Items.Add(AudioOption(name + " (no sound output)", savedSpatial));
                    spatialBox.SelectedIndex = 0;
                    spatialBox.IsEnabled = false;
                }
                spatialBox.Visibility = selected.SetSpatial ? Visibility.Visible : Visibility.Collapsed;

                // Live conflict (same preflight as rule B).
                string conflict = null;
                if (selected.SetChannels && selected.SetSpatial && hasOutput)
                {
                    string sg = AudioFormat.EffectiveSpatial(selected);
                    uint imposed = AudioFormat.ImposedMask(sg);
                    if (sg != AudioFormat.OffGuid && imposed != 0 && selected.ChannelMask != 0 && selected.ChannelMask != imposed)
                        conflict = AudioFormat.ConflictMessage(selected.ChannelMask, sg, imposed);
                }
                audioConflictText.Text = conflict ?? "";
                audioConflictText.Visibility = conflict == null ? Visibility.Collapsed : Visibility.Visible;
                SyncAudioOptionTooltips();
                LayoutSoundCard();
            }
            finally { suppressEvents = false; }
        }

        void PreviewSized(object sender, SizeChangedEventArgs e)
        {
            preview.Children.Clear();
            if (selected != null) DrawLayout(preview, selected, false);
        }

        FrameworkElement DisplayRow(DisplaySetting s, List<string> iccs)
        {
            var row = new Border { Padding = new Thickness(1, 6, 2, 7), BorderThickness = new Thickness(0, 0, 0, 1) };
            row.SetResourceReference(Border.BorderBrushProperty, "S2C313B");
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // Refresh rate, HDR and HDR profile sit to the right of the name, or below it when the window is narrow.
            var ctl = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };   // wraps when narrow
            Grid.SetColumn(ctl, 2); g.Children.Add(ctl);
            row.SizeChanged += (o, e) => {
                // Same width rule for every row (HDR and non-HDR alike) so they all line up: icon + ~200 px
                // name + refresh + HDR + profile pickers.
                bool narrow = row.ActualWidth < 682;
                // Reserve the same three picker columns on wide rows, including displays without HDR.
                ctl.Width = narrow ? double.NaN : 448;
                Grid.SetRow(ctl, narrow ? 1 : 0); Grid.SetColumn(ctl, narrow ? 1 : 2); Grid.SetColumnSpan(ctl, narrow ? 2 : 1);
                ctl.Margin = new Thickness(narrow ? -12 : 0, narrow ? 7 : 0, 0, 0);
            };

            var icon = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 22, Foreground = SubBrush,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            g.Children.Add(icon);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = s.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Name });
            var bits = new List<string> { s.Width + " × " + s.Height };
            if (s.X == 0 && s.Y == 0 && selected.Displays.Count > 1) bits.Add("main screen");
            var ld = live.FirstOrDefault(d => Switcher.Same(d.DevicePath, s.DevicePath));
            if (ld == null) bits.Add("not connected");
            info.Children.Add(new TextBlock { Text = string.Join("  ·  ", bits), Foreground = ld == null ? BadBrush : SubBrush, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetColumn(info, 1); g.Children.Add(info);

            ctl.Children.Add(RefreshPicker(s, ld));

            // Screens without HDR get no HDR controls at all.
            if (!s.HdrSupported)
            {
                var none = new TextBlock { Text = "No HDR", Foreground = SubBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14, 0, 4, 7) };
                ctl.Children.Add(none);
                row.Child = g;
                return row;
            }

            // HDR on/off
            var hdrPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            hdrPanel.Children.Add(new TextBlock { Text = "HDR", Foreground = SubBrush, FontSize = 11, Margin = new Thickness(2, 0, 0, 4) });
            var hdr = new ComboBox { Width = 108 };
            if (s.HdrSupported)
            {
                hdr.Items.Add("On"); hdr.Items.Add("Off"); hdr.Items.Add("Don't change");
                hdr.SelectedIndex = s.Hdr == "on" ? 0 : s.Hdr == "off" ? 1 : 2;
                hdr.SelectionChanged += (o, e) => {
                    s.Hdr = hdr.SelectedIndex == 0 ? "on" : hdr.SelectedIndex == 1 ? "off" : "keep";
                    Save(); RenderList(); DrawPreviewAgain();
                };
            }
            else { hdr.Items.Add("Not supported"); hdr.SelectedIndex = 0; hdr.IsEnabled = false; }
            hdrPanel.Children.Add(hdr);
            ctl.Children.Add(hdrPanel);

            // HDR colour profile
            var profPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            profPanel.Children.Add(new TextBlock { Text = "HDR colour profile", Foreground = SubBrush, FontSize = 11, Margin = new Thickness(2, 0, 0, 4) });
            var prof = new ComboBox { Width = 202 };
            prof.Items.Add("Don't change");
            var items = new List<string>(iccs);
            if (!string.IsNullOrEmpty(s.Profile) && !items.Any(i => Switcher.Same(i, s.Profile))) items.Insert(0, s.Profile);
            // Named profiles first, then the dated Windows HDR Calibration ones, newest first.
            var named = items.Where(i => !i.StartsWith("HDR Calibrated Profile", StringComparison.OrdinalIgnoreCase) && !IsSystemProfile(i)).ToList();
            var dated = items.Where(i => i.StartsWith("HDR Calibrated Profile", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(i => FileTime(i)).ToList();
            foreach (var i in named.Concat(dated)) prof.Items.Add(new ComboBoxItem { Content = DisplayName(i), Tag = i, ToolTip = i, ContentTemplate = (DataTemplate)win.FindResource("TrimText") });
            prof.SelectedIndex = 0;
            for (int i = 1; i < prof.Items.Count; i++)
                if (Switcher.Same((string)((ComboBoxItem)prof.Items[i]).Tag, s.Profile)) { prof.SelectedIndex = i; break; }
            prof.ToolTip = "Windows HDR Calibration profile to make default for this screen when switching";
            prof.SelectionChanged += (o, e) => {
                s.Profile = prof.SelectedIndex <= 0 ? "" : (string)((ComboBoxItem)prof.SelectedItem).Tag;
                Save(); RenderList();
            };
            profPanel.Children.Add(prof);
            ctl.Children.Add(profPanel);

            row.Child = g;
            return row;
        }

        /// <summary>Refresh-rate dropdown. Lists what the screen offers at the profile's resolution (read live
        /// when the screen is on, otherwise the list remembered from the last time it was on).</summary>
        FrameworkElement RefreshPicker(DisplaySetting s, LiveDisplay ld)
        {
            var panel = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            panel.Children.Add(new TextBlock { Text = "Refresh rate", Foreground = SubBrush, FontSize = 11, Margin = new Thickness(2, 0, 0, 4) });
            var box = new ComboBox { Width = 96 };
            var rates = new List<int>();
            if (ld != null && ld.Active && ld.Width == s.Width && ld.Height == s.Height) rates = Switcher.SafeRates(ld);
            if (rates.Count == 0 && s.Rates != null) rates = new List<int>(s.Rates);
            int current = ShownRate(s, ld);
            if (current > 0 && !rates.Contains(current) && rates.Count > 0 && s.RefreshHz <= 0)
            {
                // Older profile: snap its exact rate to one Windows lists (it writes 59.94 as 59), but only to a
                // close one: a list without it may be out of date, and then the profile's own rate stays.
                int fl = (int)Math.Floor(s.Hz);
                int near = rates.Contains(fl) ? fl : rates.OrderBy(r => Math.Abs(r - s.Hz)).First();
                if (Math.Abs(near - s.Hz) <= 1) current = near;
            }
            if (current > 0 && !rates.Contains(current)) { rates.Add(current); rates.Sort(); }
            foreach (var r in rates) box.Items.Add(new ComboBoxItem { Content = r + " Hz", Tag = r });
            box.SelectedIndex = rates.IndexOf(current);
            if (rates.Count == 0) { box.Items.Add("Unknown"); box.SelectedIndex = 0; box.IsEnabled = false; }
            box.ToolTip = "Refresh rate this screen is set to when switching";
            box.SelectionChanged += (o, e) => {
                if (box.SelectedItem is ComboBoxItem) { s.RefreshHz = (int)((ComboBoxItem)box.SelectedItem).Tag; Save(); RenderList(); DrawPreviewAgain(); }
            };
            panel.Children.Add(box);
            return panel;
        }

        /// <summary>The refresh rate a profile asks for, in whole Hz as Windows lists them.</summary>
        static int ShownRate(DisplaySetting s, LiveDisplay ld)
        {
            if (s.RefreshHz > 0) return s.RefreshHz;
            // Older profiles only have the exact rate from the layout: use Windows' figure if the screen runs it now.
            if (ld != null && ld.Active && ld.Rate > 0 && Math.Abs(ld.Hz - s.Hz) < 0.6) return ld.Rate;
            return (int)Math.Round(s.Hz);
        }

        void DrawPreviewAgain() { preview.Children.Clear(); if (selected != null && preview.ActualWidth > 0) DrawLayout(preview, selected, false); }

        static bool IsTv(string name) { return name != null && name.IndexOf("TV", StringComparison.OrdinalIgnoreCase) >= 0; }
        static bool IsSystemProfile(string f)
        {
            var l = f.ToLowerInvariant();
            return l == "rswop.icm" || l == "srgb color space profile.icm";
        }
        static string DisplayName(string f)
        {
            var n = System.IO.Path.GetFileNameWithoutExtension(f);
            if (n.StartsWith("HDR Calibrated Profile ", StringComparison.OrdinalIgnoreCase))
            {
                var d = FileTime(f);
                return "Calibration " + (d == DateTime.MinValue ? n.Substring(23) : d.ToString("d MMM yyyy, HH:mm"));
            }
            return n;
        }
        static DateTime FileTime(string f)
        {
            try { return File.GetLastWriteTime(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"spool\drivers\color", f)); }
            catch { return DateTime.MinValue; }
        }

        // A hardware elevation, not a generic tile: the saved desktop coordinates determine each
        // glass panel's placement and proportions. The feet are drawn behind the glass, never in it.
        static void MapLine(Canvas c, double x1, double y1, double x2, double y2, Brush stroke, double thickness)
        {
            var line = new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false };
            c.Children.Add(line);
        }

        void DrawLayout(Canvas c, Profile p, bool mini)
        {
            if (p.Displays == null) return;
            var screens = p.Displays.Where(d => d != null && d.Width > 0 && d.Height > 0).ToList();
            if (screens.Count == 0) return;
            double w = mini ? c.Width : c.ActualWidth, h = mini ? c.Height : c.ActualHeight;
            if (!(w > 0 && h > 0)) return;
            double px = mini ? 1.5 : 20, top = mini ? 1.5 : 19, bottom = mini ? 3 : 18;
            double x0 = screens.Min(d => d.X), y0 = screens.Min(d => d.Y);
            double dx = screens.Max(d => (double)d.X + d.Width) - x0, dy = screens.Max(d => (double)d.Y + d.Height) - y0;
            double scale = Math.Min((w - px * 2) / dx, (h - top - bottom) / dy);
            if (!(scale > 0)) return;
            double ox = (w - dx * scale) / 2, oy = top + (h - top - bottom - dy * scale) / 2;
            // Pitch-black OLED glass and a separate bezel, independent of the app theme.
            var bezel = Freeze(new SolidColorBrush(Color.FromRgb(0x63, 0x63, 0x63)));
            double gap = mini ? 0.7 : 2.5;
            var panes = new List<UIElement>();
            foreach (var d in screens)
            {
                bool main = d.X == 0 && d.Y == 0, tv = IsTv(d.Name);
                double sw = Math.Max(1, d.Width * scale - gap * 2), sh = Math.Max(1, d.Height * scale - gap * 2);
                double x = ox + (d.X - x0) * scale + gap, y = oy + (d.Y - y0) * scale + gap;
                double foot = mini ? 1.4 : Math.Min(9, sh * 0.13);
                if (sw > (mini ? 4 : 16) && sh > 4)
                {
                    if (tv) {
                        MapLine(c, x + sw * .17, y + sh, x + sw * .12, y + sh + foot, bezel, mini ? 1 : 2);
                        MapLine(c, x + sw * .83, y + sh, x + sw * .88, y + sh + foot, bezel, mini ? 1 : 2);
                    } else {
                        MapLine(c, x + sw * .5, y + sh, x + sw * .5, y + sh + foot, bezel, mini ? 1 : 2);
                        MapLine(c, x + sw * .37, y + sh + foot, x + sw * .63, y + sh + foot, bezel, mini ? 1 : 2);
                    }
                }
                var inside = new Grid { ClipToBounds = true };
                if (!mini && sw > 28 && sh > 20)
                {
                    var text = new StackPanel { Margin = new Thickness(5, 3, 5, 3), HorizontalAlignment = HorizontalAlignment.Center };
                    var name = Caption(d.Name, TextBrush, 13); name.HorizontalAlignment = HorizontalAlignment.Center; name.FontWeight = FontWeights.SemiBold;
                    text.Children.Add(name);
                    int hz = ShownRate(d, live.FirstOrDefault(ld => Switcher.Same(ld.DevicePath, d.DevicePath)));
                    var spec = Caption(d.Width + "\u00D7" + d.Height + (hz > 0 ? "  /  " + hz + " Hz" : ""), SubBrush, 11);
                    spec.FontFamily = OSDMono; spec.HorizontalAlignment = HorizontalAlignment.Center; spec.Margin = new Thickness(0, 3, 0, 0); text.Children.Add(spec);
                    var tags = new List<string>();
                    if (main && screens.Count > 1) tags.Add("MAIN");
                    if (d.HdrSupported && d.Hdr == "on") tags.Add("HDR");
                    if (tags.Count > 0) {
                        var tag = Caption(string.Join("  /  ", tags), main ? AccentBrush : HdrBrush, 10);
                        tag.FontFamily = OSDMono; tag.Margin = new Thickness(0, 6, 0, 0); tag.HorizontalAlignment = HorizontalAlignment.Center; text.Children.Add(tag);
                    }
                    inside.Children.Add(new Viewbox { Child = text, StretchDirection = StretchDirection.DownOnly,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                }
                var pane = new Border { Width = sw, Height = sh, CornerRadius = new CornerRadius(mini ? 1 : 3),
                    Background = Brushes.Black, BorderBrush = main ? AccentBrush : bezel,
                    BorderThickness = new Thickness(mini ? 1 : 1.2), Child = inside, ToolTip = mini ? null : d.Name };
                Canvas.SetLeft(pane, x); Canvas.SetTop(pane, y); panes.Add(pane);
            }
            foreach (var pane in panes) c.Children.Add(pane);
        }

        // ---------------- actions ----------------
        void NewProfile()
        {
            try
            {
                RefreshLive();
                var act = live.Where(d => d.Active).ToList();
                string name = act.Count == 1 ? (IsTv(act[0].Name) ? "TV only" : "Monitor only") : act.Count == 2 ? "Both screens" : act.Count + " screens";
                string baseName = name; int n = 2;
                while (store.Find(name) != null) name = baseName + " " + n++;
                var p = Switcher.CaptureCurrent(name);
                store.Profiles.Add(p);
                Save(); RegisterHotkeys();
                Select(p);
                SetStatus("Saved '" + name + "'. Click the name to rename it.", true);
                nameBox.Focus(); nameBox.SelectAll();
            }
            catch (Exception e) { SetStatus("Could not read the current setup: " + e.Message, false); }
        }

        void OverwriteSelected()
        {
            if (selected == null) return;
            if (MessageBox.Show(win, "Replace '" + selected.Name + "' with the screens, resolutions, HDR state, colour profiles and sound output Windows is using right now?",
                "DisplaySwap", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            try { Switcher.RefreshFromCurrent(selected); Save(); RefreshLive(); SetStatus("'" + selected.Name + "' updated from the current setup.", true); }
            catch (Exception e) { SetStatus(e.Message, false); }
        }

        void DeleteSelected()
        {
            if (selected == null) return;
            if (MessageBox.Show(win, "Delete '" + selected.Name + "'?", "DisplaySwap", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            int idx = store.Profiles.IndexOf(selected);
            store.Profiles.Remove(selected);
            Save(); RegisterHotkeys();
            Select(store.Profiles.Count == 0 ? null : store.Profiles[Math.Min(idx, store.Profiles.Count - 1)]);
        }

        void CommitName()
        {
            if (selected == null || suppressEvents) return;
            var n = (nameBox.Text ?? "").Trim();
            if (n == selected.Name) return;
            if (n.Length == 0 || store.Profiles.Any(p => p != selected && string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus(n.Length == 0 ? "A profile needs a name." : "There's already a profile called '" + n + "'.", false);
                nameBox.Text = selected.Name; return;
            }
            selected.Name = n;
            Save(); RenderList();
        }

        void MakeShortcut()
        {
            if (selected == null) return;
            try
            {
                var exe = Assembly.GetExecutingAssembly().Location;
                var safe = string.Concat(selected.Name.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                var lnk = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Switch to " + safe + ".lnk");
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                var t = sc.GetType();
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exe });
                t.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { "--apply \"" + selected.Name + "\"" });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { System.IO.Path.GetDirectoryName(exe) });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { exe + ",0" });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "DisplaySwap: switch to " + selected.Name });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                SetStatus("Desktop shortcut created: " + System.IO.Path.GetFileName(lnk) + " (works in Steam/Playnite too).", true);
            }
            catch (Exception e) { SetStatus("Could not create shortcut: " + e.Message, false); }
        }

        public void ApplyProfile(Profile p)
        {
            if (busy) return;
            if (Demo.On) { SetStatus("Switched to '" + p.Name + "'.", true); return; }   // screenshot mode: never switch
            busy = true;
            RenderList(); RenderDetail();
            SetStatus("Switching to '" + p.Name + "'...", null);
            Profile previous = null;
            try { previous = Switcher.CaptureCurrent("(previous setup)", true); } catch { }
            bool confirm = store.Settings.ConfirmAfterSwitch && previous != null;
            var settings = store.Settings;
            var th = new Thread(() => {
                string err = null; bool layoutUpdated = false;
                try { layoutUpdated = Switcher.Apply(p, m => Dispatcher.BeginInvoke(new Action(() => SetStatus(m, null))), settings); }
                catch (Exception e) { err = e.Message; Log.Write("[" + p.Name + "] FAILED: " + e.Message); }
                Dispatcher.BeginInvoke(new Action(() => {
                    busy = false;
                    if (layoutUpdated && store.Profiles.Contains(p)) Save();   // new refresh rate folded into the layout
                    RefreshLive();
                    if (err != null) { SetStatus("Switch to '" + p.Name + "' had a problem: " + err, false); Balloon("Switch had a problem", err, true); return; }
                    SetStatus("Switched to '" + p.Name + "'.", true);
                    if (!win.IsVisible) Balloon("DisplaySwap", "Switched to " + p.Name, false);
                    if (confirm && !ConfirmDialog.Ask(store.Settings.ConfirmSeconds))
                    {
                        previous.Name = "previous setup";
                        ApplyProfile(previous);
                    }
                }));
            }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        void SetStatus(string text, bool? ok)
        {
            statusText.Text = text;
            statusDot.Fill = ok == null ? (busy ? HdrBrush : SubBrush) : ok.Value ? GoodBrush : BadBrush;
        }

        // ---------------- stranded game session ----------------
        void CheckStranded()
        {
            if (busy) return;
            SessionSnapshot s;
            try { s = Store.LoadSession(); } catch { return; }
            if (s == null || !Session.IsStranded(s)) return;
            if (s.SavedAt == strandedPromptedFor) return;
            strandedPromptedFor = s.SavedAt;
            try {
                if (Switcher.FullyMatches(s.Setup, Displays.Live(), currentAudio, currentFormatState))
                { Store.DeleteSnapshot(); Log.Write("Stranded session: already back on the saved setup, cleared it"); return; }
            } catch { }
            var who = string.IsNullOrEmpty(s.OwnerName) ? "the launcher" : s.OwnerName.StartsWith("Playnite", StringComparison.OrdinalIgnoreCase) ? "Playnite" : s.OwnerName;
            var names = s.Setup.Displays == null ? "" : string.Join(" + ", s.Setup.Displays.Select(d => d.Name));
            Log.Write("Stranded session found (" + who + " is gone), asking to switch back");
            bool back = AskDialog.Ask("Switch back to your previous setup?",
                "A game switched your screens, but " + who + " closed before it could switch them back.\n\nPrevious setup: " + names,
                "Switch back", "Stay like this");
            Store.DeleteSnapshot();
            if (back) { s.Setup.Name = "previous setup"; ApplyProfile(s.Setup); }
            else Log.Write("Stranded session: user chose to stay");
        }

        // ---------------- TV power ----------------
        void UpdateTvUi()
        {
            var st = store.Settings;
            var d = TvPower.For(st.TvBrand);
            tvStatus.Text = pairing ? "Pairing... follow the prompt on your TV." :
                !st.TvPaired ? "Not set up. Supports LG, Samsung, Sony and Roku TVs on your network, or your own on/off commands for any other TV." :
                d.Brand == "custom" ? "Using your own on/off commands" :
                "Paired with " + d.Label + " " + (st.TvName ?? "TV") + " (" + st.TvIp + ")";
            tvPairText.Text = st.TvPaired && d.Brand != "custom" ? "Pair again" : "Find & pair TV";
            tvPairBtn.IsEnabled = tvCustomBtn.IsEnabled = !pairing;
            optTvOn.IsEnabled = optTvOff.IsEnabled = st.TvPaired;
            suppressEvents = true;
            optTvOn.IsChecked = st.TvTurnOn; optTvOff.IsChecked = st.TvTurnOff;
            suppressEvents = false;
        }

        /// <summary>The only place that scans the network: runs when the user clicks "Find & pair TV".</summary>
        void PairTv()
        {
            if (pairing) return;
            pairing = true; settingsPopup.IsOpen = false; UpdateTvUi();
            SetStatus("Looking for TVs on your network...", null);
            Log.Write("TV: scanning the network for TVs (user clicked Find & pair TV)");
            var th = new Thread(() =>
            {
                string err = null, key = null; TvInfo pick = null;
                try
                {
                    var tvs = TvDiscovery.FindAll();
                    Log.Write("TV: found " + (tvs.Count == 0 ? "nothing" : string.Join(", ", tvs.Select(x => x.Label + " " + x.Ip))));
                    if (tvs.Count == 0) throw new DisplayException("No LG, Samsung, Sony or Roku TV found. Is the TV on and on the same network? For other TVs use Custom commands.");
                    // Always let the user confirm, even with one TV found: the one that answered may be another TV
                    // in the house, and pairing makes a prompt pop up on whichever TV is picked.
                    int idx = -1;
                    Dispatcher.Invoke(new Action(() => idx = ChooseDialog.Choose("Which TV is connected to this PC?",
                        (tvs.Count == 1 ? "This TV answered on your network." : tvs.Count + " TVs answered on your network.") +
                        " Pick the one plugged into this PC; a pairing prompt will appear on that TV. If yours isn't listed, make sure it's on and press Cancel.",
                        tvs.Select(x => x.Label + "   (" + x.Ip + ")").ToList())));
                    if (idx < 0) throw new DisplayException("Pairing cancelled");
                    pick = tvs[idx];
                    var p = pick;
                    Log.Write("TV: user picked " + pick.Label + " at " + pick.Ip);
                    var drv = TvPower.For(pick.Brand);
                    var cur = store.Settings;
                    // Same TV as already paired and the saved pairing still works: keep it, no prompt on the TV.
                    if (cur.TvPaired && cur.TvIp == pick.Ip && TvPower.For(cur.TvBrand).Brand == drv.Brand && drv.PairingWorks(cur))
                    {
                        key = cur.TvKey;
                        Log.Write("TV: saved pairing still works, kept it");
                    }
                    else
                    {
                    Dispatcher.BeginInvoke(new Action(() => SetStatus("Pairing with " + p.Label + " at " + p.Ip + ". Accept the prompt on the TV if one appears...", null)));
                    key = drv.Pair(pick, (title, body) => {
                        string[] r = null;
                        Dispatcher.Invoke(new Action(() => r = InputDialog.Ask(title, body, new[] { "Key" }, new[] { "" })));
                        return r == null ? null : r[0];
                    });
                    }
                }
                catch (Exception e) { err = e.Message; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    pairing = false;
                    if (err == null)
                    {
                        var st = store.Settings;
                        st.TvBrand = pick.Brand; st.TvIp = pick.Ip; st.TvMac = pick.Mac ?? st.TvMac; st.TvName = pick.Name; st.TvKey = key ?? "";
                        if (!PickTvScreen(pick.Brand)) { UpdateTvUi(); return; }
                        Save();
                        Log.Write("TV: paired with " + pick.Label + " at " + pick.Ip + " mac " + pick.Mac);
                        SetStatus("Paired with " + pick.Label + ". Turn on the TV power options in Settings.", true);
                    }
                    else { Log.Write("TV pairing failed: " + err); SetStatus("TV pairing failed: " + err, false); }
                    UpdateTvUi();
                }));
            }) { IsBackground = true };
            th.Start();
        }

        /// <summary>Your own commands for TVs DisplaySwap can't talk to (Home Assistant, IR blaster, smart plug...).</summary>
        void SetupCustomTv()
        {
            settingsPopup.IsOpen = false;
            var st = store.Settings;
            bool wasCustom = st.TvBrand == "custom";
            var r = InputDialog.Ask("Custom TV commands",
                "For any TV: enter what turns it on and off. Use a web address (\"POST https://...\" for a POST, " +
                "e.g. a Home Assistant webhook) or a command line (runs hidden). Leave one empty to skip it.",
                new[] { "Turn on", "Turn off" }, new[] { wasCustom ? st.TvOnCommand ?? "" : "", wasCustom ? st.TvOffCommand ?? "" : "" });
            if (r == null) return;
            if (r[0].Trim().Length == 0 && r[1].Trim().Length == 0) { SetStatus("No commands entered, nothing changed.", null); return; }
            st.TvBrand = "custom"; st.TvOnCommand = r[0].Trim(); st.TvOffCommand = r[1].Trim();
            st.TvIp = null; st.TvKey = null; st.TvName = null;
            if (!PickTvScreen("custom")) { UpdateTvUi(); return; }
            Save(); UpdateTvUi();
            SetStatus("Custom TV commands saved. Turn on the TV power options in Settings.", true);
        }

        /// <summary>Work out which screen is the TV (by the brand's monitor ID), or ask.</summary>
        bool PickTvScreen(string brand)
        {
            var codes = brand == "lg" ? new[] { "GSM" } : brand == "samsung" ? new[] { "SAM", "SEC" } : brand == "sony" ? new[] { "SNY" } :
                        brand == "roku" ? new[] { "TCL", "HEC", "HIS", "SHP", "PHL", "ONN", "ELE", "INS" } : new string[0];
            var match = live.Where(d => d.DevicePath != null && codes.Any(c => d.DevicePath.IndexOf("#" + c, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            if (match.Count == 1) { store.Settings.TvDevicePath = match[0].DevicePath; return true; }
            var all = live.Where(d => d.DevicePath != null).ToList();
            int idx = ChooseDialog.Choose("Which screen is the TV?", "DisplaySwap turns the TV on and off around the profiles that use this screen.",
                all.Select(d => d.Name + (d.Active ? "" : "   (not on right now)")).ToList());
            if (idx < 0) { SetStatus("TV setup cancelled.", null); return false; }
            store.Settings.TvDevicePath = all[idx].DevicePath;
            return true;
        }

        // ---------------- tray ----------------
        void BuildTray()
        {
            trayIcon = new WF.NotifyIcon { Icon = IconMaker.TrayIcon(), Text = "DisplaySwap", Visible = true };
            trayIcon.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ShowFromTray(); };
            RebuildTrayMenu();
        }

        void RebuildTrayMenu()
        {
            if (trayIcon == null) return;
            var m = trayIcon.ContextMenuStrip;
            if (m == null)
            {
                m = new WF.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, Renderer = new DarkMenuRenderer(), Font = new SD.Font("Segoe UI", 9.5f) };
                m.ForeColor = SD.Color.FromArgb(0xE8, 0xEA, 0xF0);
                m.Opening += (s, e) => {
                    var bg = Theme.Shade("20242C"); m.BackColor = SD.Color.FromArgb(bg.R, bg.G, bg.B);   // follows the background colour
                    try { live = Displays.Live(); } catch { } ReadAudio(); PopulateTray(m);
                };
                trayIcon.ContextMenuStrip = m;
            }
            PopulateTray(m);
        }

        void PopulateTray(WF.ContextMenuStrip m)
        {
            m.Items.Clear();
            m.Items.Add(new WF.ToolStripLabel("Switch to") { ForeColor = SD.Color.FromArgb(0xA3, 0xAA, 0xB3) });
            var active = ActiveProfile();
            foreach (var p in store.Profiles)
            {
                var prof = p;
                var it = new WF.ToolStripMenuItem(p.Name) { Checked = p == active, ShortcutKeyDisplayString = p.Hotkey ?? "" };
                it.ForeColor = m.ForeColor; it.Enabled = !busy;
                it.Click += (s, e) => ApplyProfile(prof);
                m.Items.Add(it);
            }
            if (store.Profiles.Count == 0) m.Items.Add(new WF.ToolStripLabel("(no profiles yet)") { ForeColor = SD.Color.Gray });
            m.Items.Add(new WF.ToolStripSeparator());
            var open = new WF.ToolStripMenuItem("Open DisplaySwap") { ForeColor = m.ForeColor };
            open.Click += (s, e) => ShowFromTray();
            m.Items.Add(open);
            var exit = new WF.ToolStripMenuItem("Exit") { ForeColor = m.ForeColor };
            exit.Click += (s, e) => { reallyExit = true; win.Close(); };
            m.Items.Add(exit);
        }

        void UpdateTrayTooltip()
        {
            if (trayIcon == null) return;
            var a = ActiveProfile();
            var t = "DisplaySwap" + (a != null ? " - " + a.Name : "");
            trayIcon.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            RebuildTrayMenu();
        }

        void Balloon(string title, string text, bool error)
        {
            if (trayIcon == null) return;
            trayIcon.ShowBalloonTip(3000, title, text, error ? WF.ToolTipIcon.Warning : WF.ToolTipIcon.Info);
        }

        public void ShowFromTray()
        {
            win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Activate(); win.Topmost = true; win.Topmost = false;
            RefreshLive();
        }

        // ---------------- updates ----------------
        Button updateCheckBtn; TextBlock updateCheckText, updateStatus;
        UpdateInfo pendingUpdate; bool updating;

        void ShowUpdateStatus(string text, string link)
        {
            updateStatus.Inlines.Clear();
            updateStatus.Inlines.Add(new System.Windows.Documents.Run(text));
            if (link != null)
            {
                var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("What's new"));
                h.Foreground = (Brush)win.FindResource("Accent");
                h.Click += (s, e) => { try { Process.Start(link); } catch { } };
                updateStatus.Inlines.Add(new System.Windows.Documents.Run(" "));
                updateStatus.Inlines.Add(h);
            }
            updateStatus.Visibility = Visibility.Visible;
        }

        /// <summary>First click asks GitHub for the latest version; if it is newer the button turns into
        /// "Install vX", and that click downloads it, swaps the exe and restarts DisplaySwap.</summary>
        void CheckOrInstallUpdate()
        {
            if (updating) return;
            if (pendingUpdate != null) { InstallUpdate(pendingUpdate); return; }
            updating = true; updateCheckBtn.IsEnabled = false;
            ShowUpdateStatus("Checking GitHub...", null);
            ThreadPool.QueueUserWorkItem(_ => {
                UpdateInfo u = null; Exception err = null;
                try { u = Updater.Check(); } catch (Exception e) { err = e; }
                win.Dispatcher.BeginInvoke(new Action(() => {
                    updating = false; updateCheckBtn.IsEnabled = true;
                    if (err != null) { ShowUpdateStatus("Couldn't check for updates: " + Updater.Explain(err), null); return; }
                    if (!Updater.IsNewer(u)) { ShowUpdateStatus("You have the latest version (v" + Program.Version + ").", null); return; }
                    pendingUpdate = u;
                    updateCheckText.Text = "Install " + u.Tag;
                    ShowUpdateStatus(u.Tag + " is available. DisplaySwap restarts to finish; your profiles and settings are kept.", u.PageUrl);
                }));
            });
        }

        void InstallUpdate(UpdateInfo u)
        {
            if (busy) { ShowUpdateStatus("Wait for the switch to finish, then try again.", null); return; }
            if (!Updater.CanInstallHere)
            {
                ShowUpdateStatus("DisplaySwap's folder can't be written to, so it can't update itself. Download " + u.Tag + " from GitHub instead.", u.PageUrl);
                return;
            }
            updating = true; updateCheckBtn.IsEnabled = false;
            Action<string> progress = msg => win.Dispatcher.BeginInvoke(new Action(() => ShowUpdateStatus(msg, null)));
            ThreadPool.QueueUserWorkItem(_ => {
                string exe = null; Exception err = null;
                try { exe = Updater.Install(u, progress); } catch (Exception e) { err = e; }
                win.Dispatcher.BeginInvoke(new Action(() => {
                    if (err != null)
                    {
                        updating = false; updateCheckBtn.IsEnabled = true;
                        Log.Write("Update to " + u.Tag + " failed: " + err.Message);
                        ShowUpdateStatus("Update failed: " + Updater.Explain(err) + " Nothing was changed.", u.PageUrl);
                        return;
                    }
                    Log.Write("Updated to " + u.Tag + ", restarting");
                    try { Process.Start(exe, "--after-update " + Process.GetCurrentProcess().Id); }
                    catch (Exception e)
                    {
                        updating = false;
                        ShowUpdateStatus(u.Tag + " is installed but couldn't start (" + e.Message + "). Close DisplaySwap and open it again.", null);
                        return;
                    }
                    reallyExit = true;
                    win.Close();
                }));
            });
        }

        /// <summary>Shown by the new version after an update restarted it.</summary>
        public void ShowUpdated()
        {
            ShowFromTray();
            SetStatus("Updated to v" + Program.Version + ".", true);
        }

        void ExitApp()
        {
            UnregisterHotkeys();
            if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); trayIcon = null; }
            Application.Current.Shutdown();
        }

        // ---------------- hotkeys / window messages ----------------
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        void UnregisterHotkeys()
        {
            if (hwnd == null) return;
            foreach (var id in hotkeyIds.Keys) UnregisterHotKey(hwnd.Handle, id);
            hotkeyIds.Clear();
        }

        void RegisterHotkeys()
        {
            if (hwnd == null || Demo.On) return;
            UnregisterHotkeys();
            int id = 0x5100;
            var failed = new List<string>();
            foreach (var p in store.Profiles)
            {
                uint mods, vk;
                if (!ParseHotkey(p.Hotkey, out mods, out vk)) continue;
                if (RegisterHotKey(hwnd.Handle, id, mods | 0x4000 /*NOREPEAT*/, vk)) hotkeyIds[id++] = p;
                else failed.Add(p.Hotkey);
            }
            if (failed.Count > 0) SetStatus("Hotkey already used by another app: " + string.Join(", ", failed), false);
        }

        static bool ParseHotkey(string hk, out uint mods, out uint vk)
        {
            return HotkeyText.Parse(hk, out mods, out vk);
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            if (msg == 0x0312) // WM_HOTKEY
            {
                Profile p;
                if (hotkeyIds.TryGetValue(wp.ToInt32(), out p)) { ApplyProfile(p); handled = true; }
            }
            else if (msg == 0x007E) // WM_DISPLAYCHANGE
            {
                displayChangeTimer.Stop(); displayChangeTimer.Start();
            }
            return IntPtr.Zero;
        }

        static void DarkTitleBar(IntPtr h)
        {
            int on = 1;
            DwmSetWindowAttribute(h, 20, ref on, 4);            // immersive dark mode
            int backdrop = 2; DwmSetWindowAttribute(h, 38, ref backdrop, 4); // Mica (Win11), ignored elsewhere
            int caption = 0x00181311; DwmSetWindowAttribute(h, 35, ref caption, 4); // caption colour #111318 (BGR)
        }
    }

    /// <summary>The background colour setting. Every grey surface of the dark design (window, panels, cards, inputs,
    /// borders, popups) is the default background plus a fixed step, so a new background shifts them all with it.
    /// Brushes live in the Application resources as "S" + the default hex (e.g. "S1F232B"), which the XAML and the
    /// dialogs reference as DynamicResource, so a change shows at once.</summary>
    public static class Theme
    {
        static readonly Color Base = Color.FromRgb(0x11, 0x13, 0x18);
        static readonly string[] Surfaces = { "111318", "14161B", "181B21", "1F232B", "20242C", "222731", "262B35", "2A303C",
                                              "2C313B", "2E3440", "343A46", "3A404C", "4A505C", "4A5260" };
        static Color bg = Base;

        static Color Hex(string h) { uint v = Convert.ToUInt32(h, 16); return Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v); }
        static byte Step(byte b, int d) { return (byte)Math.Max(0, Math.Min(255, b + d)); }

        /// <summary>The default-design colour hex moved onto background "on".</summary>
        public static Color Shade(string hex, Color on)
        {
            var d = Hex(hex);
            if (on == Colors.Black)
            {
                // Keep the default black theme neutral, without turning its surfaces blue-grey.
                var level = Step(0, (d.R - Base.R + d.G - Base.G + d.B - Base.B) / 3);
                return Color.FromRgb(level, level, level);
            }
            return Color.FromRgb(Step(on.R, d.R - Base.R), Step(on.G, d.G - Base.G), Step(on.B, d.B - Base.B));
        }
        public static Color Shade(string hex) { return Shade(hex, bg); }

        public static Brush Brush(string hex)
        {
            var b = new SolidColorBrush(Shade(hex)); b.Freeze(); return b;
        }

        public static void Apply(Color background)
        {
            bg = background;
            if (Application.Current == null) return;
            foreach (var h in Surfaces) Application.Current.Resources["S" + h] = Brush(h);
        }

        /// <summary>Points the window XAML's surface colours at the theme brushes.</summary>
        public static string Prepare(string xaml)
        {
            xaml = xaml.Replace("{StaticResource Panel}", "{DynamicResource S181B21}").Replace("{StaticResource Card}", "{DynamicResource S1F232B}")
                       .Replace("{StaticResource CardHover}", "{DynamicResource S262B35}").Replace("{StaticResource Line}", "{DynamicResource S2C313B}");
            return System.Text.RegularExpressions.Regex.Replace(xaml, @"(\s[A-Za-z.:]+)=""#([0-9A-Fa-f]{6})""", m => {
                var attr = m.Groups[1].Value.Trim(); var hex = m.Groups[2].Value.ToUpperInvariant();
                if (attr == "Color" || Array.IndexOf(Surfaces, hex) < 0) return m.Value;   // only brush attributes of surface colours
                return m.Groups[1].Value + "=\"{DynamicResource S" + hex + "}\"";
            });
        }
    }

    /// <summary>Hotkey text such as "Ctrl+Shift+T" to and from RegisterHotKey modifiers and virtual-key codes.</summary>
    public static class HotkeyText
    {
        public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4, Win = 0x8;

        static readonly Dictionary<string, uint> Named = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) {
            { "Space", 0x20 }, { "PageUp", 0x21 }, { "PageDown", 0x22 }, { "End", 0x23 }, { "Home", 0x24 },
            { "Left", 0x25 }, { "Up", 0x26 }, { "Right", 0x27 }, { "Down", 0x28 }, { "Insert", 0x2D }, { "Delete", 0x2E },
            { "Pause", 0x13 },
        };

        /// <summary>Name of a key that can be used in a hotkey, or null.</summary>
        public static string KeyName(uint vk)
        {
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();          // A-Z
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();          // 0-9
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);          // F1-F24
            if (vk >= 0x60 && vk <= 0x69) return "Num" + (vk - 0x60);            // numpad 0-9
            foreach (var kv in Named) if (kv.Value == vk) return kv.Key;
            return null;
        }

        public static string Format(uint mods, uint vk)
        {
            var name = KeyName(vk);
            if (name == null) return null;
            var parts = new List<string>();
            if ((mods & Ctrl) != 0) parts.Add("Ctrl");
            if ((mods & Alt) != 0) parts.Add("Alt");
            if ((mods & Shift) != 0) parts.Add("Shift");
            if ((mods & Win) != 0) parts.Add("Win");
            parts.Add(name);
            return string.Join("+", parts);
        }

        public static bool Parse(string hk, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(hk)) return false;
            foreach (var part in hk.Split('+'))
            {
                var t = part.Trim();
                uint named;
                if (t.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) mods |= Ctrl;
                else if (t.Equals("Alt", StringComparison.OrdinalIgnoreCase)) mods |= Alt;
                else if (t.Equals("Shift", StringComparison.OrdinalIgnoreCase)) mods |= Shift;
                else if (t.Equals("Win", StringComparison.OrdinalIgnoreCase)) mods |= Win;
                else if (t.Length == 1 && char.IsLetterOrDigit(t[0])) vk = char.ToUpperInvariant(t[0]);
                else if (Named.TryGetValue(t, out named)) vk = named;
                else if (t.StartsWith("Num", StringComparison.OrdinalIgnoreCase)) { int n; if (int.TryParse(t.Substring(3), out n) && n >= 0 && n <= 9) vk = (uint)(0x60 + n); }
                else if (t.StartsWith("F", StringComparison.OrdinalIgnoreCase)) { int n; if (int.TryParse(t.Substring(1), out n) && n >= 1 && n <= 24) vk = (uint)(0x70 + n - 1); }
            }
            return vk != 0 && mods != 0;
        }
    }

    /// <summary>"Press the keys you want" dialog. Returns the hotkey text, or null if cancelled.</summary>
    public static class HotkeyDialog
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public static string Ask(string profileName, Window owner)
        {
            string result = null, pending = null;
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false, Title = "DisplaySwap",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            if (owner != null && owner.IsVisible) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var sub = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3));
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = "Hotkey for '" + profileName + "'", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White });
            sp.Children.Add(new TextBlock {
                Text = "Press the keys you want, for example Ctrl+Shift+T. Use Ctrl, Alt or Win with it, so normal keys in games keep working. Esc cancels.",
                TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = sub, FontSize = 13, Margin = new Thickness(0, 8, 0, 16) });
            var keys = new TextBlock { Text = "Waiting for keys…", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = sub,
                HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new Border { Background = Theme.Brush("14161B"), CornerRadius = new CornerRadius(10),
                BorderBrush = Theme.Brush("343A46"), BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 14, 16, 14), Child = keys });
            var note = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Margin = new Thickness(0, 10, 0, 0), Foreground = sub };
            sp.Children.Add(note);
            var ok = new Button { Content = "Save", Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(0, 0, 10, 0), IsEnabled = false, Focusable = false };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(22, 8, 22, 8), Focusable = false };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            btns.Children.Add(ok); btns.Children.Add(cancel); sp.Children.Add(btns);
            if (owner != null)   // the main window's dark button styles
            {
                var accent = owner.TryFindResource("AccentBtn") as Style; var plain = owner.TryFindResource("Btn") as Style;
                if (accent != null) ok.Style = accent;
                if (plain != null) cancel.Style = plain;
            }
            w.Content = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp, MinWidth = 420 };

            var bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80));
            var good = new SolidColorBrush(Color.FromRgb(0xA8, 0xC8, 0xB7));
            w.PreviewKeyDown += (s, e) => {
                e.Handled = true;
                var key = e.Key == Key.System ? e.SystemKey : e.Key;
                bool ctrl = Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
                bool alt = Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
                bool shift = Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);
                bool winKey = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
                bool anyMod = ctrl || alt || shift || winKey;
                if (key == Key.Escape && !anyMod) { w.Close(); return; }
                if (key == Key.Enter && !anyMod) { if (pending != null) { result = pending; w.Close(); } return; }
                uint mods = (ctrl ? HotkeyText.Ctrl : 0) | (alt ? HotkeyText.Alt : 0) | (shift ? HotkeyText.Shift : 0) | (winKey ? HotkeyText.Win : 0);
                if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                    key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin)
                {
                    if (pending == null) { keys.Text = HotkeyText.Format(mods, 0x41).Replace("+A", "+…"); keys.Foreground = sub; }
                    return;
                }
                uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                var text = HotkeyText.Format(mods, vk);
                pending = null; ok.IsEnabled = false;
                if (text == null) { keys.Text = "Waiting for keys…"; keys.Foreground = sub; note.Foreground = bad; note.Text = "That key can't be used. Try a letter, number or F key."; return; }
                keys.Text = text;
                if (!ctrl && !alt && !winKey) { keys.Foreground = bad; note.Foreground = bad; note.Text = "Add Ctrl, Alt or Win, so the key still works normally everywhere else."; return; }
                // Check that Windows lets us have it (Windows itself and other apps reserve some combos).
                var h = new WindowInteropHelper(w).Handle;
                if (!RegisterHotKey(h, 0x5FFF, mods | 0x4000, vk)) { keys.Foreground = bad; note.Foreground = bad; note.Text = text + " is already used by Windows or another app. Try a different one."; return; }
                UnregisterHotKey(h, 0x5FFF);
                keys.Foreground = Brushes.White; note.Foreground = good; note.Text = "Press Enter or Save to use it.";
                pending = text; ok.IsEnabled = true;
            };
            ok.Click += (s, e) => { result = pending; w.Close(); };
            cancel.Click += (s, e) => w.Close();
            w.Loaded += (s, e) => { w.Activate(); w.Focus(); };
            w.ShowDialog();
            return result;
        }
    }

    /// <summary>Colour picker: hue/saturation wheel, brightness bar and a hex box. Returns the colour, or null if
    /// cancelled. <paramref name="preview"/> gets every colour while picking. Colours too light for the app's light
    /// text can't be saved.</summary>
    public static class ColourDialog
    {
        const double Wheel = 220, MaxLight = 0.35;

        public static Color? Ask(Color start, Window owner, Action<Color> preview)
        {
            Color? result = null;
            double h, s, v; ToHsv(start, out h, out s, out v);
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, ShowInTaskbar = false, Title = "DisplaySwap",
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            if (owner != null && owner.IsVisible) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var sub = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3));
            var line = Theme.Brush("343A46");

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = "Background colour", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White });
            sp.Children.Add(new TextBlock { Text = "Pick a colour on the wheel, then set how bright it is. Keep it dark: the text is light.",
                TextWrapping = TextWrapping.Wrap, MaxWidth = 300, Foreground = sub, FontSize = 13, Margin = new Thickness(0, 8, 0, 16) });

            // wheel (drawn once at full brightness, at 2x for sharp edges on high-DPI screens)
            var wheelHost = new Grid { Width = Wheel, Height = Wheel, Background = Brushes.Transparent, Cursor = Cursors.Cross, HorizontalAlignment = HorizontalAlignment.Center };
            wheelHost.Children.Add(new Image { Source = DrawWheel((int)(Wheel * 2)), Width = Wheel, Height = Wheel });
            var marks = new Canvas { IsHitTestVisible = false };
            var marker = new Ellipse { Width = 16, Height = 16, Stroke = Brushes.White, StrokeThickness = 2.5 };
            marks.Children.Add(marker); wheelHost.Children.Add(marks);
            sp.Children.Add(wheelHost);

            // brightness bar
            sp.Children.Add(new TextBlock { Text = "Brightness", Foreground = sub, FontSize = 12, Margin = new Thickness(0, 16, 0, 6) });
            var barGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            var bar = new Grid { Height = 20, Width = Wheel + 80, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            bar.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = barGrad, BorderBrush = line, BorderThickness = new Thickness(1) });
            var barMarks = new Canvas { IsHitTestVisible = false };
            var thumb = new Ellipse { Width = 20, Height = 20, Stroke = Brushes.White, StrokeThickness = 2.5 };
            barMarks.Children.Add(thumb); bar.Children.Add(barMarks);
            sp.Children.Add(bar);

            // preview + hex
            var row = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var swatch = new Border { Width = 44, Height = 32, CornerRadius = new CornerRadius(7), BorderBrush = line, BorderThickness = new Thickness(1) };
            row.Children.Add(swatch);
            var hex = new TextBox { Width = 110, Padding = new Thickness(8, 5, 8, 5), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 7,
                Background = Theme.Brush("14161B"), Foreground = Brushes.White, CaretBrush = Brushes.White,
                BorderBrush = line, BorderThickness = new Thickness(1) };
            Grid.SetColumn(hex, 1); row.Children.Add(hex);
            sp.Children.Add(row);
            var note = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, Margin = new Thickness(0, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80)) };
            sp.Children.Add(note);

            var ok = new Button { Content = "Save", Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(22, 8, 22, 8), IsCancel = true };
            if (owner != null)
            {
                var accent = owner.TryFindResource("AccentBtn") as Style; var plain = owner.TryFindResource("Btn") as Style;
                if (accent != null) ok.Style = accent;
                if (plain != null) cancel.Style = plain;
            }
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            btns.Children.Add(ok); btns.Children.Add(cancel); sp.Children.Add(btns);
            var frame = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp };
            w.Content = frame;

            bool fromHex = false;
            Color current = start;
            Action update = () => {
                current = FromHsv(h, s, v);
                double r = s * Wheel / 2, a = h * Math.PI / 180;
                Canvas.SetLeft(marker, Wheel / 2 + r * Math.Cos(a) - 8); Canvas.SetTop(marker, Wheel / 2 - r * Math.Sin(a) - 8);
                marker.Fill = new SolidColorBrush(FromHsv(h, s, 1));
                barGrad.GradientStops.Clear();
                barGrad.GradientStops.Add(new GradientStop(Colors.Black, 0));
                barGrad.GradientStops.Add(new GradientStop(FromHsv(h, s, 1), 1));
                Canvas.SetLeft(thumb, v * (bar.Width - 20)); thumb.Fill = new SolidColorBrush(current);
                swatch.Background = new SolidColorBrush(current);
                if (!fromHex) hex.Text = string.Format("#{0:X2}{1:X2}{2:X2}", current.R, current.G, current.B);
                bool tooLight = Light(current) > MaxLight;
                note.Text = tooLight ? "Too light for the light text. Turn the brightness down." : "";
                ok.IsEnabled = !tooLight;
                if (!tooLight)
                {
                    // the dialog follows the colour too, a step lighter like the app's cards (default #111318 -> #1F232B)
                    frame.Background = new SolidColorBrush(Theme.Shade("1F232B", current));
                    if (preview != null) preview(current);
                }
            };

            Action<Point> pickWheel = p => {
                double dx = p.X - Wheel / 2, dy = Wheel / 2 - p.Y;
                h = (Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360;
                s = Math.Min(1, Math.Sqrt(dx * dx + dy * dy) / (Wheel / 2));
                update();
            };
            wheelHost.MouseLeftButtonDown += (o, e) => { wheelHost.CaptureMouse(); pickWheel(e.GetPosition(wheelHost)); };
            wheelHost.MouseMove += (o, e) => { if (wheelHost.IsMouseCaptured) pickWheel(e.GetPosition(wheelHost)); };
            wheelHost.MouseLeftButtonUp += (o, e) => wheelHost.ReleaseMouseCapture();

            Action<Point> pickBar = p => { v = Math.Max(0, Math.Min(1, (p.X - 10) / (bar.Width - 20))); update(); };
            bar.MouseLeftButtonDown += (o, e) => { bar.CaptureMouse(); pickBar(e.GetPosition(bar)); };
            bar.MouseMove += (o, e) => { if (bar.IsMouseCaptured) pickBar(e.GetPosition(bar)); };
            bar.MouseLeftButtonUp += (o, e) => bar.ReleaseMouseCapture();

            hex.TextChanged += (o, e) => {
                if (!hex.IsKeyboardFocused) return;   // only while typing
                var t = hex.Text.Trim().TrimStart('#');
                uint val;
                if (t.Length != 6 || !uint.TryParse(t, System.Globalization.NumberStyles.HexNumber, null, out val)) return;
                ToHsv(Color.FromRgb((byte)(val >> 16), (byte)(val >> 8), (byte)val), out h, out s, out v);
                fromHex = true; update(); fromHex = false;
            };

            ok.Click += (o, e) => { result = current; w.Close(); };
            cancel.Click += (o, e) => w.Close();
            w.Loaded += (o, e) => { update(); w.Activate(); };
            w.ShowDialog();
            return result;
        }

        static double Light(Color c) { return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0; }

        static BitmapSource DrawWheel(int size)
        {
            var px = new byte[size * size * 4];
            double c = size / 2.0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double dx = x + 0.5 - c, dy = c - (y + 0.5), d = Math.Sqrt(dx * dx + dy * dy) / c;
                    if (d > 1 + 1.0 / c) continue;
                    double alpha = Math.Max(0, Math.Min(1, (1 - d) * c + 0.5));   // soft edge
                    var col = FromHsv((Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360, Math.Min(1, d), 1);
                    int i = (y * size + x) * 4;   // premultiplied BGRA
                    px[i] = (byte)(col.B * alpha); px[i + 1] = (byte)(col.G * alpha); px[i + 2] = (byte)(col.R * alpha); px[i + 3] = (byte)(255 * alpha);
                }
            var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, px, size * 4);
            bmp.Freeze();
            return bmp;
        }

        public static Color FromHsv(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, r, g, b;
            if (h < 60) { r = c; g = x; b = 0; } else if (h < 120) { r = x; g = c; b = 0; } else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; } else if (h < 300) { r = x; g = 0; b = c; } else { r = c; g = 0; b = x; }
            return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
        }

        public static void ToHsv(Color col, out double h, out double s, out double v)
        {
            double r = col.R / 255.0, g = col.G / 255.0, b = col.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            v = max; s = max == 0 ? 0 : d / max;
            if (d == 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }
    }

    /// <summary>Dark dialog with labelled text boxes. Returns the values, or null if cancelled.</summary>
    public static class InputDialog
    {
        public static string[] Ask(string title, string body, string[] labels, string[] values)
        {
            string[] result = null;
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = true, Title = "DisplaySwap", FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            var sub = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3));
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White });
            sp.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Foreground = sub, FontSize = 13, Margin = new Thickness(0, 8, 0, 14) });
            var boxes = new List<TextBox>();
            for (int i = 0; i < labels.Length; i++)
            {
                sp.Children.Add(new TextBlock { Text = labels[i], Foreground = sub, FontSize = 12, Margin = new Thickness(0, 4, 0, 4) });
                var tb = new TextBox { Text = values[i] ?? "", Width = 460, Padding = new Thickness(8, 6, 8, 6), FontSize = 13,
                    Background = Theme.Brush("14161B"), Foreground = Brushes.White, CaretBrush = Brushes.White,
                    BorderBrush = Theme.Brush("343A46"), BorderThickness = new Thickness(1) };
                boxes.Add(tb); sp.Children.Add(tb);
            }
            var ok = new Button { Content = "Save", Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(22, 8, 22, 8), IsCancel = true };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            btns.Children.Add(ok); btns.Children.Add(cancel); sp.Children.Add(btns);
            w.Content = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp };
            ok.Click += (s, e) => { result = boxes.Select(x => x.Text).ToArray(); w.Close(); };
            cancel.Click += (s, e) => w.Close();
            w.Loaded += (s, e) => { w.Activate(); if (boxes.Count > 0) boxes[0].Focus(); };
            w.ShowDialog();
            return result;
        }
    }

    /// <summary>Dark dialog with one button per choice. Returns the index, or -1 if cancelled.</summary>
    public static class ChooseDialog
    {
        public static int Choose(string title, string body, System.Collections.Generic.List<string> options)
        {
            int result = -1;
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = true, Title = "DisplaySwap", FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White });
            sp.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3)), FontSize = 13, Margin = new Thickness(0, 8, 0, 16) });
            for (int i = 0; i < options.Count; i++)
            {
                int k = i;
                var btn = new Button { Content = options[i], Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(0, 0, 0, 8), HorizontalContentAlignment = HorizontalAlignment.Left };
                btn.Click += (s, e) => { result = k; w.Close(); };
                sp.Children.Add(btn);
            }
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(22, 8, 22, 8), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            cancel.Click += (s, e) => w.Close();
            sp.Children.Add(cancel);
            w.Content = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp, MinWidth = 400 };
            w.Loaded += (s, e) => w.Activate();
            w.ShowDialog();
            return result;
        }
    }

    /// <summary>Simple dark yes/no dialog.</summary>
    public static class AskDialog
    {
        public static bool Ask(string title, string body, string yes, string no)
        {
            bool result = false;
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = true, Title = "DisplaySwap", FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            var t = new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
            var b = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3)), FontSize = 13, Margin = new Thickness(0, 8, 0, 20) };
            var yesBtn = new Button { Content = yes, Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
            var noBtn = new Button { Content = no, Padding = new Thickness(22, 8, 22, 8), IsCancel = true };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            btns.Children.Add(yesBtn); btns.Children.Add(noBtn);
            var sp = new StackPanel(); sp.Children.Add(t); sp.Children.Add(b); sp.Children.Add(btns);
            w.Content = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp, MinWidth = 400 };
            yesBtn.Click += (s, e) => { result = true; w.Close(); };
            noBtn.Click += (s, e) => w.Close();
            w.Loaded += (s, e) => { w.Activate(); yesBtn.Focus(); };
            w.ShowDialog();
            return result;
        }
    }

    public static class ConfirmDialog
    {
        public static bool Ask(int seconds)
        {
            bool keep = false;
            var w = new Window {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = true, Title = "DisplaySwap", FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            };
            var title = new TextBlock { Text = "Keep this display setup?", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
            var sub = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xA3, 0xAA, 0xB3)), FontSize = 13, Margin = new Thickness(0, 6, 0, 18) };
            var keepBtn = new Button { Content = "Keep", Padding = new Thickness(22, 8, 22, 8), Margin = new Thickness(0, 0, 10, 0), IsDefault = true };
            var revertBtn = new Button { Content = "Go back", Padding = new Thickness(22, 8, 22, 8), IsCancel = true };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            btns.Children.Add(keepBtn); btns.Children.Add(revertBtn);
            var sp = new StackPanel(); sp.Children.Add(title); sp.Children.Add(sub); sp.Children.Add(btns);
            w.Content = new Border { Background = Theme.Brush("1F232B"), CornerRadius = new CornerRadius(14), Padding = new Thickness(28, 24, 28, 22),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xA9, 0xD4, 0xFB)), BorderThickness = new Thickness(1.5), Child = sp, MinWidth = 380 };
            int left = seconds;
            Action upd = () => sub.Text = "Going back to the previous setup in " + left + " s";
            upd();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            t.Tick += (s, e) => { left--; upd(); if (left <= 0) { t.Stop(); w.Close(); } };
            keepBtn.Click += (s, e) => { keep = true; w.Close(); };
            revertBtn.Click += (s, e) => w.Close();
            w.Loaded += (s, e) => { t.Start(); w.Activate(); keepBtn.Focus(); };
            w.ShowDialog();
            t.Stop();
            return keep;
        }
    }

    public static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static bool Enabled
        {
            get {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("DisplaySwap") != null;
            }
            set {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("DisplaySwap", "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray");
                    else k.DeleteValue("DisplaySwap", false);
                }
            }
        }
    }

    class DarkMenuRenderer : WF.ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }
        protected override void OnRenderItemText(WF.ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.ForeColor; base.OnRenderItemText(e); }
        // Active profile: a blue dot in the check column, so every name lines up.
        protected override void OnRenderItemCheck(WF.ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle; float d = 7f;
            e.Graphics.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
            using (var b = new SD.SolidBrush(SD.Color.FromArgb(0xA9, 0xD4, 0xFB)))
                e.Graphics.FillEllipse(b, r.X + (r.Width - d) / 2f, r.Y + (r.Height - d) / 2f, d, d);
        }
        class DarkColors : WF.ProfessionalColorTable
        {
            // the same shades as the app's popups, so the menu follows the background colour setting
            static SD.Color T(string hex) { var c = Theme.Shade(hex); return SD.Color.FromArgb(c.R, c.G, c.B); }
            static SD.Color Bg { get { return T("20242C"); } }
            static SD.Color Hi { get { return T("2E3440"); } }
            static SD.Color Ln { get { return T("343A46"); } }
            public override SD.Color ToolStripDropDownBackground { get { return Bg; } }
            public override SD.Color MenuBorder { get { return Ln; } }
            public override SD.Color MenuItemBorder { get { return Hi; } }
            public override SD.Color MenuItemSelected { get { return Hi; } }
            public override SD.Color MenuItemSelectedGradientBegin { get { return Hi; } }
            public override SD.Color MenuItemSelectedGradientEnd { get { return Hi; } }
            public override SD.Color SeparatorDark { get { return Ln; } }
            public override SD.Color SeparatorLight { get { return Ln; } }
            public override SD.Color ImageMarginGradientBegin { get { return Bg; } }
            public override SD.Color ImageMarginGradientMiddle { get { return Bg; } }
            public override SD.Color ImageMarginGradientEnd { get { return Bg; } }
        }
    }

    /// <summary>The same two-screen mark supplies the app header and all icon sizes.</summary>
    public static class IconMaker
    {
        static readonly Geometry Rear = Geometry.Parse("M 11,9.5 L 31,9.5 Q 34,9.5 34,12.5 L 34,26");
        static readonly Geometry Front = Geometry.Parse("M 9.5,14 L 26,14 Q 29,14 29,17 L 29,25 Q 29,28 26,28 L 9.5,28 Q 6.5,28 6.5,25 L 6.5,17 Q 6.5,14 9.5,14 Z");
        static readonly Geometry Stand = Geometry.Parse("M 17.75,28 L 17.75,32 M 12.75,32 L 22.75,32");

        static SolidColorBrush Solid(byte r, byte g, byte b) { return new SolidColorBrush(Color.FromRgb(r, g, b)); }
        static Pen Stroke(Brush brush, double width)
        {
            return new Pen(brush, width) {
                StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
            };
        }

        static DrawingGroup Mark(bool small)
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 40, 40));
                dc.DrawRoundedRectangle(Solid(0x12, 0x14, 0x18), Stroke(Solid(0x47, 0x52, 0x60), small ? 1.5 : 0.9), new Rect(0.9, 0.9, 38.2, 38.2), 8.4, 8.4);
                dc.DrawGeometry(null, Stroke(Solid(0x83, 0x9A, 0xAE), small ? 2.5 : 1.65), Rear);
                var frontPen = Stroke(Solid(0xDA, 0xE5, 0xED), small ? 2.6 : 1.8);
                dc.DrawGeometry(Brushes.Black, frontPen, Front);
                dc.DrawGeometry(null, frontPen, Stand);
                dc.DrawLine(Stroke(Solid(0xA9, 0xD4, 0xFB), small ? 2.8 : 2.0), new Point(10.5, 23.5), new Point(14.5, 23.5));
            }
            drawing.Freeze();
            return drawing;
        }

        public static ImageSource BrandImage()
        {
            var image = new DrawingImage(Mark(false));
            image.Freeze();
            return image;
        }

        static byte[] Png(int size)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(size / 40.0, size / 40.0));
                dc.DrawDrawing(Mark(size <= 24));
                dc.Pop();
            }
            var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var ms = new MemoryStream()) { png.Save(ms); return ms.ToArray(); }
        }


        /// <summary>Multi-size PNG-compressed .ico.</summary>
        public static byte[] IcoBytes()
        {
            int[] sizes = { 16, 20, 24, 32, 48, 64, 256 };
            var pngs = sizes.Select(x => Png(x)).ToList();
            using (var ms = new MemoryStream()) using (var w = new BinaryWriter(ms))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                    w.Write(pngs[i].Length); w.Write(offset); offset += pngs[i].Length;
                }
                foreach (var p in pngs) w.Write(p);
                return ms.ToArray();
            }
        }

        public static void WriteIco(string path) { File.WriteAllBytes(path, IcoBytes()); }

        public static SD.Icon TrayIcon()
        {
            using (var ms = new MemoryStream(IcoBytes())) return new SD.Icon(ms, WF.SystemInformation.SmallIconSize);
        }

        public static ImageSource WpfIcon()
        {
            var ms = new MemoryStream(IcoBytes());
            return BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
    }
}
