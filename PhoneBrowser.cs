using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

internal sealed class PhoneBrowser : Window
{
    private readonly ComboBox devices = new() { MinWidth = 250 };
    private readonly ListBox folders = new();
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button refresh = new() { Content = "Refresh phones" };
    private readonly Button up = new() { Content = "Up" };
    private readonly Button open = new() { Content = "Open folder" };
    private readonly Button choose = new() { Content = "Use this folder", IsDefault = false };
    private readonly List<PhoneDirectory> trail = new();
    private bool busy, closed;
    private PhoneDirectory? Current => trail.Count == 0 ? null : trail[^1];

    internal StorageLocation? Location { get; private set; }

    internal PhoneBrowser()
    {
        Title = "Browse phone storage";
        Width = 600;
        Height = 450;
        MinWidth = 430;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var layout = new DockPanel { Margin = new Thickness(12) };
        Content = layout;

        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var picker = new DockPanel();
        DockPanel.SetDock(refresh, Dock.Right);
        picker.Children.Add(refresh);
        picker.Children.Add(devices);
        header.Children.Add(picker);
        hint.Margin = new Thickness(0, 8, 0, 8);
        header.Children.Add(hint);

        var footer = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        foreach (var button in new[] { up, open, choose, cancel })
        {
            button.Margin = new Thickness(0, 8, 6, 0);
            button.Padding = new Thickness(8, 4, 8, 4);
            footer.Children.Add(button);
        }
        layout.Children.Add(folders);

        Loaded += async (_, _) => await RefreshDevices();
        Closed += (_, _) => closed = true;
        refresh.Click += async (_, _) => await RefreshDevices();
        devices.SelectionChanged += async (_, _) =>
        {
            if (!busy)
                await Browse(new List<PhoneDirectory>(), reset: true);
        };
        up.Click += async (_, _) => await Browse(trail.GetRange(0, trail.Count - 1));
        open.Click += async (_, _) => await OpenSelection();
        folders.MouseDoubleClick += async (_, _) => await OpenSelection();
        folders.SelectionChanged += (_, _) => SetEnabled();
        choose.Click += (_, _) =>
        {
            if (devices.SelectedItem is PhoneDevice phone && Current is PhoneDirectory folder)
            {
                Location = new StorageLocation(folder.Path, phone.Id, phone.Name);
                DialogResult = true;
            }
        };
        SetEnabled();
    }

    private void SetEnabled()
    {
        devices.IsEnabled = folders.IsEnabled = refresh.IsEnabled = !busy;
        up.IsEnabled = choose.IsEnabled = !busy && Current != null;
        open.IsEnabled = !busy && folders.SelectedItem is PhoneDirectory;
    }

    private async Task RefreshDevices()
    {
        busy = true;
        SetEnabled();
        trail.Clear();
        folders.ItemsSource = null;
        devices.ItemsSource = null;
        hint.Text = "Looking for phones…";
        try
        {
            PhoneDevice[] available = await Task.Run(PhoneFolder.Devices);
            if (closed)
                return;
            devices.ItemsSource = available;
            devices.SelectedIndex = available.Length > 0 ? 0 : -1;
            if (available.Length == 0)
                hint.Text = "Unlock the phone, enable USB File transfer (MTP), then refresh.";
        }
        catch (Exception e) { if (!closed) hint.Text = e.Message; }
        finally
        {
            busy = false;
            if (!closed)
                SetEnabled();
        }
        if (!closed && devices.SelectedItem is PhoneDevice)
            await Browse(new List<PhoneDirectory>(), reset: true);
    }

    private async Task OpenSelection()
    {
        if (busy || folders.SelectedItem is not PhoneDirectory directory)
            return;
        var next = new List<PhoneDirectory>(trail) { directory };
        await Browse(next);
    }

    private async Task Browse(List<PhoneDirectory> next, bool reset = false)
    {
        if (busy || devices.SelectedItem is not PhoneDevice phone)
            return;
        if (reset)
        {
            trail.Clear();
            folders.ItemsSource = null;
        }
        busy = true;
        SetEnabled();
        hint.Text = "Opening phone storage…";
        PhoneDirectory? folder = next.Count == 0 ? null : next[^1];
        try
        {
            PhoneDirectory[] children = await Task.Run(() => PhoneFolder.Browse(phone, folder?.Path));
            if (closed)
                return;
            trail.Clear();
            trail.AddRange(next);
            folders.ItemsSource = children;
            hint.Text = folder?.Path ?? (children.Length > 0 ? "Open a storage volume to choose a folder." :
                "No storage is visible. Unlock the phone and enable USB File transfer (MTP).");
        }
        catch (Exception e) { if (!closed) hint.Text = $"Could not browse the phone. {e.Message}"; }
        finally
        {
            busy = false;
            if (!closed)
                SetEnabled();
        }
    }
}
