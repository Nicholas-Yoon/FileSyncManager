using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal sealed record StorageLocation(string Path, string? DeviceId = null, string? DeviceName = null)
{
    public override string ToString() => DeviceId == null ? Path : $"{DeviceName} · {Path}";

    public StorageFolder Open(bool writable) =>
        DeviceId == null ? new LocalFolder(Path) : new PhoneFolder(this, writable);
}

public class MainWindow : Window
{
    private sealed class FolderInput
    {
        public TextBox Text { get; } = new();
        public DockPanel Row { get; } = new() { Margin = new Thickness(0, 4, 0, 8) };
        public StorageLocation? Phone { get; set; }
        public string SavedPath { get; set; } = "";

        public StorageLocation GetLocation()
        {
            if (Phone != null)
                return Phone;
            if (string.IsNullOrWhiteSpace(Text.Text))
                throw new IOException("Choose both folders.");
            return new StorageLocation(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Text.Text)));
        }
    }

    private readonly FolderInput source = new(), target = new();
    private readonly CheckBox hash = new() { Content = "SHA-256 content comparison", Foreground = Brushes.White };
    private readonly DataGrid grid = new() { AutoGenerateColumns = false, CanUserAddRows = false };
    private readonly ObservableCollection<Entry> entries = new();
    private readonly TextBlock status = new() { Text = "Ready", Foreground = Brushes.White };
    private readonly TextBlock counts = new() { Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 4) };
    private readonly TextBox log = new()
    {
        IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 100
    };
    private readonly ProgressBar progress = new() { Height = 8 };
    private readonly Button compare = new() { Content = "Compare Files" };
    private readonly Button copy = new() { Content = "Copy Selected", IsEnabled = false };
    private readonly Button cancel = new() { Content = "Cancel", IsEnabled = false };
    private readonly Button selectAll = new() { Content = "Select All" };
    private readonly Button selectNone = new() { Content = "Clear Selection" };
    private CancellationTokenSource? operation;
    private (StorageLocation Source, StorageLocation Target)? scanned;
    private static string Settings => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileSyncManager", "folders.txt");

    [STAThread]
    public static void Main() => new Application().Run(new MainWindow());

    public MainWindow()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version!;
        Title = $"File Sync Manager v{version.ToString(3)}";
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/Copy.ico", UriKind.Absolute));
        Width = 1000;
        Height = 700;
        MinWidth = 650;
        MinHeight = 450;
        Background = new SolidColorBrush(Color.FromRgb(25, 27, 32));
        Foreground = Brushes.White;

        var panel = new DockPanel { Margin = new Thickness(16) };
        Content = panel;
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);
        AddFolder(top, "Source Folder", source);
        AddFolder(top, "Target Folder", target);
        top.Children.Add(hash);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        top.Children.Add(buttons);
        foreach (var button in new[] { compare, copy, cancel, selectAll, selectNone })
        {
            button.Margin = new Thickness(0, 8, 8, 8);
            button.Padding = new Thickness(12, 6, 12, 6);
            buttons.Children.Add(button);
        }
        selectAll.Click += (_, _) => SetSelection(true);
        selectNone.Click += (_, _) => SetSelection(false);

        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(bottom);
        bottom.Children.Add(counts);
        bottom.Children.Add(status);
        bottom.Children.Add(progress);
        bottom.Children.Add(log);

        grid.ItemsSource = entries;
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Copy", Binding = new Binding(nameof(Entry.Selected)) });
        foreach (var property in new[] { nameof(Entry.Status), nameof(Entry.Path), nameof(Entry.Size), nameof(Entry.Modified) })
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = property, Binding = new Binding(property), IsReadOnly = true,
                Width = property == nameof(Entry.Path) ? new DataGridLength(1, DataGridLengthUnitType.Star) : DataGridLength.Auto
            });
        }

        panel.Children.Add(grid);
        compare.Click += async (_, _) => await Run(false);
        copy.Click += async (_, _) => await Run(true);
        cancel.Click += (_, _) => operation?.Cancel();
        hash.Checked += (_, _) => InvalidateComparison();
        hash.Unchecked += (_, _) => InvalidateComparison();
        Closing += (_, e) =>
        {
            if (operation == null)
                return;
            operation.Cancel();
            e.Cancel = true;
            status.Text = "Cancelling. Close again after the current operation ends.";
        };

        try
        {
            var saved = File.ReadAllLines(Settings);
            source.SavedPath = source.Text.Text = saved.ElementAtOrDefault(0) ?? "";
            target.SavedPath = target.Text.Text = saved.ElementAtOrDefault(1) ?? "";
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void AddFolder(StackPanel top, string title, FolderInput input)
    {
        top.Children.Add(new TextBlock { Text = title });
        top.Children.Add(input.Row);
        var phone = new Button { Content = "Phone", Width = 110 };
        var pc = new Button { Content = "PC", Width = 95, Margin = new Thickness(0, 0, 4, 0) };
        foreach (var button in new[] { phone, pc })
        {
            DockPanel.SetDock(button, Dock.Right);
            input.Row.Children.Add(button);
        }
        input.Row.Children.Add(input.Text);

        input.Text.TextChanged += (_, _) =>
        {
            input.Phone = null;
            input.Text.IsReadOnly = false;
            InvalidateComparison();
        };
        pc.Click += (_, _) =>
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog();
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                return;
            input.Phone = null;
            input.Text.IsReadOnly = false;
            input.Text.Text = dialog.SelectedPath;
            InvalidateComparison();
        };
        phone.Click += (_, _) =>
        {
            var dialog = new PhoneBrowser { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Location == null)
                return;
            input.Text.Text = dialog.Location.ToString();
            input.Phone = dialog.Location;
            input.Text.IsReadOnly = true;
            InvalidateComparison();
        };
    }

    private void InvalidateComparison()
    {
        if (scanned != null)
        {
            scanned = null;
            entries.Clear();
            status.Text = "Compare again.";
            counts.Text = "";
            progress.Value = 0;
        }
        copy.IsEnabled = false;
    }

    private void CommitSelection()
    {
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void SetSelection(bool selected)
    {
        CommitSelection();
        foreach (var entry in entries)
            entry.Selected = selected;
        grid.Items.Refresh();
    }

    private void Note(string message) => Dispatcher.Invoke(() =>
    {
        log.AppendText(message + Environment.NewLine);
        log.ScrollToEnd();
    });

    private void SaveSettings(StorageLocation from, StorageLocation to)
    {
        if (from.DeviceId == null)
            source.SavedPath = from.Path;
        if (to.DeviceId == null)
            target.SavedPath = to.Path;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
            File.WriteAllLines(Settings, new[] { source.SavedPath, target.SavedPath });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Note($"Could not save local folder settings: {e.Message}");
        }
    }

    private async Task Run(bool copying)
    {
        if (operation != null)
            return;

        CommitSelection();
        StorageLocation from, to;
        try
        {
            from = source.GetLocation();
            to = target.GetLocation();
            if (from.DeviceId != null && to.DeviceId != null)
                throw new IOException("Choose a PC folder at one end of a phone transfer.");
            if (from.DeviceId == null && to.DeviceId == null &&
                (LocalFolder.Inside(from.Path, to.Path) || LocalFolder.Inside(to.Path, from.Path)))
                throw new IOException("Choose existing, separate folders.");
        }
        catch (Exception e)
        {
            status.Text = e.Message;
            return;
        }

        var chosen = entries.Where(entry => entry.Selected).ToArray();
        if (copying)
        {
            if (scanned is not { } previous || previous.Source != from || previous.Target != to)
            {
                status.Text = "Compare again first.";
                return;
            }
            if (chosen.Length == 0)
            {
                status.Text = "Select items to copy.";
                return;
            }
            if (MessageBox.Show(this, chosen.Any(e => e.Target != null) ? "Copy selected files from Source to Target and replace selected existing files?" : "Copy selected new files from Source to Target?",
                "Confirm", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
        }
        else
            entries.Clear();

        scanned = null;
        bool precise = hash.IsChecked == true;
        operation = new CancellationTokenSource();
        CancellationToken token = operation.Token;
        compare.IsEnabled = copy.IsEnabled = source.Row.IsEnabled = target.Row.IsEnabled = grid.IsEnabled = hash.IsEnabled =
            selectAll.IsEnabled = selectNone.IsEnabled = false;
        cancel.IsEnabled = true;
        progress.Value = 0;
        progress.IsIndeterminate = !copying;
        int totalFiles = chosen.Count(e => !e.Source.IsDirectory);
        int totalFolders = chosen.Length - totalFiles;
        int copiedFiles = 0, copiedFolders = 0, failed = 0;
        void ShowCopyProgress()
        {
            double percent = 100.0 * (copiedFiles + copiedFolders) / chosen.Length;
            progress.Value = percent;
            counts.Text = $"Files copied: {copiedFiles:N0} / {totalFiles:N0} | Folders: {copiedFolders:N0} / {totalFolders:N0} | Failed: {failed:N0} | Progress: {percent:F2}%";
        }
        var elapsed = new System.Diagnostics.Stopwatch();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        int total = 0, compared = 0;
        bool counted = false;
        void ShowCompareProgress()
        {
            string time = SyncEngine.FormatElapsed(elapsed.Elapsed);
            if (!counted)
            {
                counts.Text = $"Scanning source files… | Progress: — | Elapsed: {time}";
                return;
            }
            double percent = total == 0 ? 100.0 : 100.0 * compared / total;
            progress.IsIndeterminate = false;
            progress.Value = percent;
            counts.Text = $"Total files: {total:N0} | Compared: {compared:N0} / {total:N0} | Progress: {percent:F2}% | Elapsed: {time}";
        }
        if (copying) ShowCopyProgress();
        else
        {
            elapsed.Start();
            timer.Tick += (_, _) => ShowCompareProgress();
            ShowCompareProgress();
            timer.Start();
        }
        log.Clear();
        status.Text = copying ? "Copying…" : "Comparing…";

        try
        {
            if (copying)
            {
                int completed = await Task.Run(() =>
                {
                    using var input = from.Open(false);
                    using var output = to.Open(true);
                    return SyncEngine.Copy(input, output, chosen, token, Note, (files, folders, errors) => Dispatcher.Invoke(() =>
                    {
                        copiedFiles = files;
                        copiedFolders = folders;
                        failed = errors;
                        ShowCopyProgress();
                    }));
                }, token);
                status.Text = $"Copied {completed}/{chosen.Length} items. Compare again.";
            }
            else
            {
                int skipped = 0;
                var differences = await Task.Run(() =>
                {
                    using var input = from.Open(false);
                    using var output = to.Open(false);
                    return SyncEngine.Compare(input, output, token, message =>
                    {
                        skipped++;
                        Note(message);
                    }, (done, count) => Dispatcher.Invoke(() =>
                    {
                        compared = done;
                        total = count;
                        counted = true;
                        ShowCompareProgress();
                    }), precise);
                }, token);
                token.ThrowIfCancellationRequested();
                foreach (var difference in differences)
                    entries.Add(difference);
                scanned = (from, to);
                elapsed.Stop();
                timer.Stop();
                ShowCompareProgress();
                counts.Text += $" | New files: {entries.Count(e => e.Target == null):N0} | Changed: {entries.Count(e => e.Target != null):N0}";
                status.Text = skipped == 0 ? $"{entries.Count} files to review" :
                    $"{entries.Count} files to review. {skipped} scan issues, see log.";
                SaveSettings(from, to);
            }
        }
        catch (OperationCanceledException) { status.Text = "Cancelled. Compare again."; }
        catch (Exception e) { status.Text = e.Message; }
        finally
        {
            timer.Stop();
            elapsed.Stop();
            if (!copying && scanned == null) ShowCompareProgress();
            operation.Dispose();
            operation = null;
            compare.IsEnabled = source.Row.IsEnabled = target.Row.IsEnabled = grid.IsEnabled = hash.IsEnabled =
                selectAll.IsEnabled = selectNone.IsEnabled = true;
            copy.IsEnabled = scanned != null && entries.Count > 0;
            cancel.IsEnabled = progress.IsIndeterminate = false;
        }
    }
}
