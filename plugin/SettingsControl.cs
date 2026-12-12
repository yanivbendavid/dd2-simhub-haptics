using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DD2Haptics
{
    public class SettingsControl : UserControl
    {
        readonly DD2HapticsPlugin _p;
        readonly TextBlock _status = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        readonly StackPanel _devicesPanel = new StackPanel();

        public SettingsControl(DD2HapticsPlugin plugin)
        {
            _p = plugin;
            var s = _p.Settings;
            var root = new StackPanel { Margin = new Thickness(16), MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };

            root.Children.Add(new TextBlock { Text = "Dragon's Dogma 2 – bass shaker hits", FontSize = 18, Margin = new Thickness(0, 0, 0, 10) });

            var enabled = new CheckBox { Content = "Enabled", IsChecked = s.Enabled };
            enabled.Click += (o, e) => { s.Enabled = enabled.IsChecked == true; _p.SaveSettings(); };
            root.Children.Add(enabled);

            root.Children.Add(SliderRow("Master strength (%)", 0, 100, s.Volume * 100, v => s.Volume = v / 100));
            root.Children.Add(SliderRow("Your hits – frequency (Hz)", 20, 100, s.DealtFrequency, v => s.DealtFrequency = v));
            root.Children.Add(SliderRow("Hits on you – frequency (Hz)", 20, 100, s.TakenFrequency, v => s.TakenFrequency = v));
            root.Children.Add(SliderRow("Other hits – frequency (Hz)", 20, 100, s.OtherFrequency, v => s.OtherFrequency = v));
            root.Children.Add(SliderRow("Pulse length (ms)", 40, 400, s.DurationMs, v => s.DurationMs = v));

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(Btn("Test: your hit", () => _p.Trigger("dealt", 1.0)));
            buttons.Children.Add(Btn("Test: hit on you", () => _p.Trigger("taken", 1.0)));
            root.Children.Add(buttons);

            root.Children.Add(new TextBlock { Text = "Outputs and channels", FontSize = 15, Margin = new Thickness(0, 18, 0, 4) });
            var devButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            devButtons.Children.Add(Btn("Import from ShakeIt", () =>
            {
                _p.ImportFromShakeIt(out var msg);
                _p.SaveSettings(); _p.StartAudio(); BuildDevices();
                MessageBox.Show(msg, "DD2 Haptics");
            }));
            var addCombo = new ComboBox { MinWidth = 260, Margin = new Thickness(0, 0, 8, 0) };
            foreach (var d in DD2HapticsPlugin.ListDevices()) addCombo.Items.Add(new ComboBoxItem { Content = d.FriendlyName, Tag = d.ID });
            devButtons.Children.Add(addCombo);
            devButtons.Children.Add(Btn("Add output", () =>
            {
                if (!(addCombo.SelectedItem is ComboBoxItem it)) return;
                var id = (string)it.Tag;
                if (s.Devices.Any(d => d.DeviceId == id)) return;
                s.Devices.Add(new DeviceSettings { DeviceId = id, Name = (string)it.Content });
                _p.SaveSettings(); _p.StartAudio(); BuildDevices();
            }));
            root.Children.Add(devButtons);
            root.Children.Add(_devicesPanel);
            BuildDevices();

            root.Children.Add(new TextBlock { Text = "Hit file written by the game script", Margin = new Thickness(0, 14, 0, 2) });
            var path = new TextBox { Text = s.HitFile };
            path.LostFocus += (o, e) => { s.HitFile = path.Text.Trim(); _p.SaveSettings(); };
            root.Children.Add(path);

            root.Children.Add(_status);
            root.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Opacity = 0.75,
                Text = "Properties for ShakeIt custom effects / dashboards: DD2HapticsPlugin.Pulse (0-100), " +
                       "DD2HapticsPlugin.HitCount, DD2HapticsPlugin.LastKind."
            });

            Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (o, e) =>
            {
                var txt = _p.Status + "\nHits received from game: " + _p.HitCountForUi + "   (last: " + _p.LastHitForUi + ")";
                if (!_p.HasRouting(false)) txt += "\n⚠ No channel has 'Your hits' ticked – your hits will be silent.";
                if (!_p.HasRouting(true)) txt += "\n⚠ No channel has 'Hits on you' ticked – hits on you will be silent.";
                _status.Text = txt;
            };
            Loaded += (o, e) => timer.Start();
            Unloaded += (o, e) => { timer.Stop(); _p.SaveSettings(); };
        }

        void BuildDevices()
        {
            _devicesPanel.Children.Clear();
            var live = DD2HapticsPlugin.ListDevices();
            foreach (var ds in _p.Settings.Devices.ToList())
            {
                var dev = live.FirstOrDefault(d => string.Equals(d.ID, ds.DeviceId, StringComparison.OrdinalIgnoreCase));
                if (dev != null) DD2HapticsPlugin.EnsureChannels(ds, dev.AudioClient.MixFormat.Channels);

                var box = new GroupBox { Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(8) };
                var header = new StackPanel { Orientation = Orientation.Horizontal };
                var en = new CheckBox { IsChecked = ds.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                en.Click += (o, e) => { ds.Enabled = en.IsChecked == true; _p.SaveSettings(); _p.StartAudio(); };
                header.Children.Add(en);
                header.Children.Add(new TextBlock { Text = ds.Name + (dev == null ? "   (not connected)" : ""), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                var remove = new Button { Content = "Remove", Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(6, 0, 6, 0) };
                remove.Click += (o, e) => { _p.Settings.Devices.Remove(ds); _p.SaveSettings(); _p.StartAudio(); BuildDevices(); };
                header.Children.Add(remove);
                box.Header = header;

                var grid = new Grid();
                foreach (var w in new[] { 40, 150, 90, 100, 200, 70 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
                AddRow(grid, 0, new UIElement[] { Hdr("Ch"), Hdr("Name"), Hdr("Your hits"), Hdr("Hits on you"), Hdr("Level"), Hdr("") });

                for (int i = 0; i < ds.Channels.Count; i++)
                {
                    var ch = ds.Channels[i];
                    int idx = i;
                    var name = new TextBox { Text = ch.Name, Margin = new Thickness(0, 2, 8, 2) };
                    name.LostFocus += (o, e) => { ch.Name = name.Text; _p.SaveSettings(); };
                    var dealt = new CheckBox { IsChecked = ch.Dealt, VerticalAlignment = VerticalAlignment.Center };
                    dealt.Click += (o, e) => { ch.Dealt = dealt.IsChecked == true; _p.SaveSettings(); };
                    var taken = new CheckBox { IsChecked = ch.Taken, VerticalAlignment = VerticalAlignment.Center };
                    taken.Click += (o, e) => { ch.Taken = taken.IsChecked == true; _p.SaveSettings(); };
                    var lvlText = new TextBlock { Text = $"{ch.Gain:0}%", Width = 38, VerticalAlignment = VerticalAlignment.Center };
                    var lvl = new Slider { Minimum = 0, Maximum = 100, Value = ch.Gain, Width = 150, VerticalAlignment = VerticalAlignment.Center, IsSnapToTickEnabled = true, TickFrequency = 1 };
                    lvl.ValueChanged += (o, e) => { ch.Gain = lvl.Value; lvlText.Text = $"{lvl.Value:0}%"; };
                    lvl.PreviewMouseUp += (o, e) => _p.SaveSettings();
                    var lvlPanel = new StackPanel { Orientation = Orientation.Horizontal };
                    lvlPanel.Children.Add(lvl); lvlPanel.Children.Add(lvlText);
                    var test = new Button { Content = "Test", Margin = new Thickness(0, 2, 0, 2) };
                    test.Click += (o, e) => _p.Trigger("dealt", 1.0, ds, idx);
                    AddRow(grid, i + 1, new UIElement[] { new TextBlock { Text = (i + 1).ToString(), VerticalAlignment = VerticalAlignment.Center }, name, dealt, taken, lvlPanel, test });
                }
                box.Content = grid;
                _devicesPanel.Children.Add(box);
            }
            if (_p.Settings.Devices.Count == 0)
                _devicesPanel.Children.Add(new TextBlock { Text = "No outputs. Click 'Import from ShakeIt' or add one.", Opacity = 0.7 });
        }

        static TextBlock Hdr(string t) => new TextBlock { Text = t, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 4) };

        static void AddRow(Grid g, int row, UIElement[] cells)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < cells.Length; c++)
            {
                Grid.SetRow(cells[c], row); Grid.SetColumn(cells[c], c);
                g.Children.Add(cells[c]);
            }
        }

        static Button Btn(string text, Action a)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (o, e) => a();
            return b;
        }

        FrameworkElement SliderRow(string label, double min, double max, double value, Action<double> set)
        {
            var panel = new StackPanel();
            var lbl = new TextBlock { Text = $"{label}: {value:0}", Margin = new Thickness(0, 10, 0, 2) };
            var slider = new Slider { Minimum = min, Maximum = max, Value = value, IsSnapToTickEnabled = true, TickFrequency = 1, MaxWidth = 500, HorizontalAlignment = HorizontalAlignment.Left, Width = 500 };
            slider.ValueChanged += (o, e) => { set(slider.Value); lbl.Text = $"{label}: {slider.Value:0}"; };
            slider.PreviewMouseUp += (o, e) => _p.SaveSettings();
            panel.Children.Add(lbl);
            panel.Children.Add(slider);
            return panel;
        }
    }
}
