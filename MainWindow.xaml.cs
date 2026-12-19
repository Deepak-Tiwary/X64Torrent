using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using MonoTorrent;
using MonoTorrent.Client;

namespace X64Torrent;

public class TorrentRow : INotifyPropertyChanged
{
    public TorrentManager Manager { get; }
    public string Source { get; }
    public bool IsMagnet { get; }
    public string SaveDir { get; }
    public TorrentRow(TorrentManager m, string source, bool magnet, string saveDir) { Manager = m; Source = source; IsMagnet = magnet; SaveDir = saveDir; }

    public string Name => Manager.Name;
    public string Size => Manager.Torrent is null ? "—" : Fmt(Manager.Torrent.Size);
    public double Progress => Manager.Progress;
    public string ProgressText => $"{Manager.Progress:0.0}%";
    public string Status => Manager.State.ToString() switch
    {
        "Hashing" or "HashingPaused" or "FetchingHashes" => "Checking",
        "Metadata" => "Fetching info",
        var s => s
    };
    public string Down => Fmt(Manager.Monitor.DownloadRate) + "/s";
    public string Up => Fmt(Manager.Monitor.UploadRate) + "/s";
    public int Peers => Manager.OpenConnections;
    public string Eta
    {
        get
        {
            var rate = Manager.Monitor.DownloadRate;
            if (Manager.Torrent is null || Manager.Complete || rate <= 0) return "—";
            var remaining = (long)(Manager.Torrent.Size * (1 - Manager.Progress / 100.0));
            var t = TimeSpan.FromSeconds(Math.Min(remaining / (double)rate, 99 * 3600));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.Seconds}s";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public static string Fmt(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {u[i]}";
    }
}

public record SavedItem(string Kind, string Source, string? SavePath = null);
public record AppSettings(string? DownloadDir = null, int MaxDownKBs = 0, int MaxUpKBs = 0);

public partial class MainWindow : Window
{
    readonly string appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "X64Torrent");
    readonly string sessionFile;
    readonly string torrentsDir;
    string downloadDir;
    readonly string settingsFile;
    AppSettings appSettings = new();
    bool closeDone;
    ICollectionView? view;
    string filter = "All";
    readonly ClientEngine engine;
    readonly ObservableCollection<TorrentRow> rows = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(appDir);
        sessionFile = Path.Combine(appDir, "session.json");
        torrentsDir = Path.Combine(appDir, "torrents");
        Directory.CreateDirectory(torrentsDir);
        settingsFile = Path.Combine(appDir, "settings.json");
        try { if (File.Exists(settingsFile)) appSettings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile)) ?? new(); } catch { }
        downloadDir = !string.IsNullOrWhiteSpace(appSettings.DownloadDir)
            ? appSettings.DownloadDir!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "X64Torrent");
        try { Directory.CreateDirectory(downloadDir); } catch { }

        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(appDir, "cache"),
            AllowPortForwarding = true,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            MaximumDownloadRate = appSettings.MaxDownKBs * 1024,
            MaximumUploadRate = appSettings.MaxUpKBs * 1024,
            // speed tuning: more peers, more simultaneous connection attempts, bigger disk cache
            MaximumConnections = 600,
            MaximumHalfOpenConnections = 40,
            MaximumOpenFiles = 100,
            DiskCacheBytes = 64 * 1024 * 1024,
            AllowLocalPeerDiscovery = true,
        };
        engine = new ClientEngine(settings.ToSettings());

        view = CollectionViewSource.GetDefaultView(rows);
        view.Filter = FilterRow;
        Grid.ItemsSource = view;
        rows.CollectionChanged += (_, _) => UpdateEmptyHint();
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Loaded += async (_, _) => { UpdateEmptyHint(); await RestoreSession(); UpdateEmptyHint(); };
        Closing += MainWindow_Closing;
    }

    static TorrentSettings FastTorrentSettings()
    {
        var b = new TorrentSettingsBuilder { MaximumConnections = 200 };
        return b.ToSettings();
    }

    void SaveSettings()
    {
        try { File.WriteAllText(settingsFile, JsonSerializer.Serialize(appSettings)); } catch { }
    }

    async void Limits_Click(object s, RoutedEventArgs e)
    {
        var down = Prompt("Max download speed in KB/s (0 = unlimited):", appSettings.MaxDownKBs.ToString(), "Speed limits", "Next");
        if (down is null) return;
        var up = Prompt("Max upload speed in KB/s (0 = unlimited):", appSettings.MaxUpKBs.ToString(), "Speed limits", "Save");
        if (up is null) return;
        if (!int.TryParse(down, out var d) || !int.TryParse(up, out var u) || d < 0 || u < 0)
        {
            MessageBox.Show("Please enter whole numbers (0 or more).", "Speed limits");
            return;
        }
        appSettings = appSettings with { MaxDownKBs = d, MaxUpKBs = u };
        SaveSettings();
        try
        {
            var b = new EngineSettingsBuilder(engine.Settings);
            b.MaximumDownloadRate = d * 1024;
            b.MaximumUploadRate = u * 1024;
            await engine.UpdateSettingsAsync(b.ToSettings());
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Could not apply limits"); }
    }

    async void Window_KeyDown(object s, System.Windows.Input.KeyEventArgs e)
    {
        var ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
        if (e.Key == System.Windows.Input.Key.Delete && Grid.SelectedItems.Count > 0)
        {
            e.Handled = true;
            Remove_Click(s, new RoutedEventArgs());
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.V && Clipboard.ContainsText())
        {
            var txt = Clipboard.GetText().Trim();
            if (txt.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) { e.Handled = true; await AddMagnet(txt); }
        }
        else if (ctrl && e.Key == System.Windows.Input.Key.O)
        {
            e.Handled = true;
            AddFile_Click(s, new RoutedEventArgs());
        }
    }

    void Grid_DoubleClick(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Grid.SelectedItem is TorrentRow) OpenFolder_Click(s, new RoutedEventArgs());
    }

    bool FilterRow(object o)
    {
        if (o is not TorrentRow r) return false;
        return filter switch
        {
            "Downloading" => r.Status == "Downloading",
            "Seeding" => r.Status == "Seeding",
            "Paused" => r.Status == "Paused" || r.Status == "Stopped",
            _ => true,
        };
    }

    void Filter_Checked(object s, RoutedEventArgs e)
    {
        if (s is System.Windows.Controls.RadioButton rb && rb.Tag is string t)
        {
            filter = t;
            view?.Refresh();
            UpdateEmptyHint();
        }
    }

    void UpdateEmptyHint()
    {
        if (EmptyHint is null) return; // Checked event can fire while the XAML is still loading
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Grid_SelectionChanged(object s, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (StartBtn is null || PauseBtn is null || RemoveBtn is null) return;
        bool any = Grid.SelectedItems.Count > 0;
        StartBtn.IsEnabled = any; PauseBtn.IsEnabled = any; RemoveBtn.IsEnabled = any;
    }

    void Tick()
    {
        foreach (var r in rows) r.Refresh();
        if (filter != "All") view?.Refresh();
        DownText.Text = TorrentRow.Fmt(engine.TotalDownloadRate) + "/s";
        UpText.Text = TorrentRow.Fmt(engine.TotalUploadRate) + "/s";
        StatusText.Text = $"{rows.Count} torrent(s)   Save to: {downloadDir}" +
                          (appSettings.MaxDownKBs > 0 || appSettings.MaxUpKBs > 0 ? $"   Limits: down {appSettings.MaxDownKBs} / up {appSettings.MaxUpKBs} KB/s" : "");
    }

    async Task AddTorrentFile(string path)
    {
        try
        {
            // keep a private copy so the session survives if the original is moved
            var copy = Path.Combine(torrentsDir, Guid.NewGuid() + ".torrent");
            File.Copy(path, copy);
            try
            {
                var torrent = await Torrent.LoadAsync(copy);
                if (rows.Any(r => r.Manager.InfoHashes.Equals(torrent.InfoHashes)))
                    throw new InvalidOperationException("This torrent is already in the list.");
                var mgr = await engine.AddAsync(torrent, downloadDir, FastTorrentSettings());
                rows.Add(new TorrentRow(mgr, copy, false, downloadDir));
                await mgr.StartAsync();
            }
            catch { try { File.Delete(copy); } catch { } throw; }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Could not add torrent"); }
    }

    async Task AddMagnet(string uri, string? savePath = null)
    {
        try
        {
            var magnet = MagnetLink.Parse(uri.Trim());
            var dir = savePath ?? downloadDir;
            var mgr = await engine.AddAsync(magnet, dir, FastTorrentSettings());
            rows.Add(new TorrentRow(mgr, uri.Trim(), true, dir));
            await mgr.StartAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Could not add magnet"); }
    }

    async void AddFile_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Torrent files (*.torrent)|*.torrent", Multiselect = true };
        if (dlg.ShowDialog() == true)
            foreach (var f in dlg.FileNames) await AddTorrentFile(f);
    }

    async void AddMagnet_Click(object s, RoutedEventArgs e)
    {
        var clip = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        var uri = Prompt("Paste magnet link:", clip.StartsWith("magnet:") ? clip : "", "Add magnet", "Add");
        if (!string.IsNullOrWhiteSpace(uri)) await AddMagnet(uri);
    }

    async void Window_Drop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var f in files.Where(f => f.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)))
                await AddTorrentFile(f);
    }

    IEnumerable<TorrentRow> Selected => Grid.SelectedItems.Cast<TorrentRow>().ToList();

    async void Start_Click(object s, RoutedEventArgs e) { foreach (var r in Selected) { try { await r.Manager.StartAsync(); } catch (Exception ex) { StatusText.Text = ex.Message; } } }
    async void Pause_Click(object s, RoutedEventArgs e) { foreach (var r in Selected) { try { await r.Manager.PauseAsync(); } catch (Exception ex) { StatusText.Text = ex.Message; } } }

    async void Remove_Click(object s, RoutedEventArgs e)
    {
        var sel = Selected.ToList();
        if (sel.Count == 0) return;
        if (MessageBox.Show($"Remove {sel.Count} torrent(s) from the list? Downloaded files are kept.", "Remove",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        foreach (var r in sel)
        {
            try
            {
                await r.Manager.StopAsync();
                await engine.RemoveAsync(r.Manager);
                rows.Remove(r);
                if (!r.IsMagnet) { try { File.Delete(r.Source); } catch { } }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Could not remove torrent"); }
        }
    }

    void OpenFolder_Click(object s, RoutedEventArgs e)
    {
        var path = (Grid.SelectedItem as TorrentRow)?.SaveDir ?? downloadDir;
        if (!Directory.Exists(path)) path = downloadDir;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    void SetFolder_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Default download folder", InitialDirectory = downloadDir };
        if (dlg.ShowDialog() == true)
        {
            downloadDir = dlg.FolderName; Directory.CreateDirectory(downloadDir);
            appSettings = appSettings with { DownloadDir = downloadDir };
            SaveSettings();
        }
    }

    async Task RestoreSession()
    {
        try
        {
            if (!File.Exists(sessionFile)) return;
            var items = JsonSerializer.Deserialize<List<SavedItem>>(File.ReadAllText(sessionFile)) ?? new();
            foreach (var it in items)
            {
                try
                {
                    var dir = !string.IsNullOrWhiteSpace(it.SavePath) ? it.SavePath! : downloadDir;
                    if (it.Kind == "magnet") await AddMagnet(it.Source, dir);
                    else if (File.Exists(it.Source))
                    {
                        var t = await Torrent.LoadAsync(it.Source);
                        var m = await engine.AddAsync(t, dir, FastTorrentSettings());
                        rows.Add(new TorrentRow(m, it.Source, false, dir));
                        await m.StartAsync();
                    }
                }
                catch { /* skip a bad entry, keep the rest */ }
            }
        }
        catch { /* ignore corrupt session */ }
    }

    async void MainWindow_Closing(object? s, CancelEventArgs e)
    {
        if (closeDone) return;
        e.Cancel = true; // keep the window until the engine has stopped cleanly (fast-resume is saved)
        try
        {
            var items = rows.Select(r => new SavedItem(r.IsMagnet ? "magnet" : "file", r.Source, r.SaveDir)).ToList();
            File.WriteAllText(sessionFile, JsonSerializer.Serialize(items));
        }
        catch { }
        timer.Stop();
        Hide();
        try { await engine.StopAllAsync(); } catch { }
        closeDone = true;
        Close();
    }

    string? Prompt(string label, string initial, string title, string okText)
    {
        var box = new System.Windows.Controls.TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 10) };
        var ok = new System.Windows.Controls.Button { Content = okText, IsDefault = true, Width = 80, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = label });
        panel.Children.Add(box); panel.Children.Add(ok);
        var win = new Window { Title = title, Content = panel, Width = 520, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ok.Click += (_, _) => win.DialogResult = true;
        box.Focus();
        return win.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
