using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BuzzGUI.Interfaces;

namespace WDE.PedalOscData
{
    /// <summary>
    /// Settings window for Pedal OSC Data. Master (machines in song) / detail (that machine's global
    /// params) with per-parameter checkboxes and a live, measured byte-budget meter. Lists are built
    /// in code (dynamic counts) - the Patcher idiom. The machine is the single source of truth for the
    /// selection; this control only reads it and calls its mutators.
    /// </summary>
    public partial class GUI : UserControl, IMachineGUI
    {
        static readonly SolidColorBrush RowSelBrush = new(Color.FromRgb(0x1E, 0x3A, 0x5F));
        static readonly SolidColorBrush TextBrush   = new(Color.FromRgb(0xE0, 0xE0, 0xE0));
        static readonly SolidColorBrush MutedBrush  = new(Color.FromRgb(0x9A, 0xA0, 0xA6));
        static readonly SolidColorBrush GreenBrush  = new(Color.FromRgb(0x1D, 0x9E, 0x75));
        static readonly SolidColorBrush AmberBrush  = new(Color.FromRgb(0xEF, 0x9F, 0x27));
        static readonly SolidColorBrush RedBrush    = new(Color.FromRgb(0xE2, 0x4B, 0x4A));

        PedalOscDataMachine? machine;
        string? selectedMachine;
        bool building;   // guards checkbox events fired while we repopulate

        public GUI() { InitializeComponent(); }

        // ── IMachineGUI ───────────────────────────────────────────────────────
        IMachine? _iMachine;
        public IMachine Machine
        {
            get => _iMachine!;
            set
            {
                _iMachine = value;
                machine   = value?.ManagedMachine as PedalOscDataMachine;
                if (machine == null) return;

                BuildMachineList();
                if (selectedMachine == null)
                {
                    var names = machine.GetSongMachineNames();
                    if (names.Length > 0) selectedMachine = names[0];
                }
                BuildParamList();
                RefreshMeter();
                RefreshSummary();
                RefreshDest();
            }
        }

        // ── Master: machines in song ──────────────────────────────────────────
        void BuildMachineList()
        {
            building = true;
            MachineList.Children.Clear();
            foreach (string name in machine.GetSongMachineNames())
            {
                var row = new DockPanel { Margin = new Thickness(0), LastChildFill = true };
                if (name == selectedMachine) row.Background = RowSelBrush;

                var cb = new CheckBox
                {
                    IsChecked = machine.IsMachineIncluded(name),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 3, 6, 3),
                    Tag = name
                };
                cb.Checked   += MachineCheck_Changed;
                cb.Unchecked += MachineCheck_Changed;
                DockPanel.SetDock(cb, Dock.Left);

                int pc = machine.GetSelectedParams(name).Length;
                var count = new TextBlock
                {
                    Text = pc > 0 ? pc.ToString() : "",
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                DockPanel.SetDock(count, Dock.Right);

                var label = new TextBlock
                {
                    Text = name,
                    Foreground = TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                label.MouseLeftButtonUp += (_, __) => { selectedMachine = name; BuildMachineList(); BuildParamList(); };

                row.Children.Add(cb);
                row.Children.Add(count);
                row.Children.Add(label);
                MachineList.Children.Add(row);
            }
            building = false;
        }

        void MachineCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (building || machine == null) return;
            var cb = (CheckBox)sender;
            string name = (string)cb.Tag;
            machine.SetMachineIncluded(name, cb.IsChecked == true);
            selectedMachine = name;
            BuildMachineList();
            BuildParamList();
            RefreshMeter();
            RefreshSummary();
        }

        // ── Detail: selected machine's params ─────────────────────────────────
        void BuildParamList()
        {
            building = true;
            ParamList.Children.Clear();
            ParamHeader.Text = selectedMachine ?? "Parameters";
            if (machine == null || selectedMachine == null) { building = false; return; }

            string filter = (Search.Text ?? "").Trim().ToLowerInvariant();
            foreach (string p in machine.GetGlobalParamNames(selectedMachine))
            {
                if (filter.Length > 0 && !p.ToLowerInvariant().Contains(filter)) continue;
                var cb = new CheckBox
                {
                    Content = p,
                    Foreground = TextBrush,
                    IsChecked = machine.IsParamSelected(selectedMachine, p),
                    Margin = new Thickness(6, 3, 6, 3),
                    Tag = p
                };
                cb.Checked   += ParamCheck_Changed;
                cb.Unchecked += ParamCheck_Changed;
                ParamList.Children.Add(cb);
            }
            building = false;
        }

        void ParamCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (building || machine == null || selectedMachine == null) return;
            var cb = (CheckBox)sender;

            // Guard the byte budget: if ticking this on would overflow the frame, refuse and revert.
            if (cb.IsChecked == true)
            {
                int before = machine.EstimateBundleBytes();
                machine.SetParamSelected(selectedMachine, (string)cb.Tag, true);
                if (machine.EstimateBundleBytes() > machine.MaxBundleBytesPublic)
                {
                    machine.SetParamSelected(selectedMachine, (string)cb.Tag, false);
                    building = true; cb.IsChecked = false; building = false;
                    FlashMeterFull();
                    return;
                }
            }
            else
            {
                machine.SetParamSelected(selectedMachine, (string)cb.Tag, false);
            }
            BuildMachineList();
            RefreshMeter();
            RefreshSummary();
        }

        void BtnAll_Click(object sender, RoutedEventArgs e)
        {
            if (machine == null || selectedMachine == null) return;
            machine.SetAllParams(selectedMachine, true);
            // SetAllParams may overshoot the budget; resolve trims the packet, but keep the UI honest.
            BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary();
        }

        void BtnNone_Click(object sender, RoutedEventArgs e)
        {
            if (machine == null || selectedMachine == null) return;
            machine.SetAllParams(selectedMachine, false);
            BuildMachineList(); BuildParamList(); RefreshMeter(); RefreshSummary();
        }

        void Search_TextChanged(object sender, TextChangedEventArgs e) => BuildParamList();

        // ── Meter / summary / destination ─────────────────────────────────────
        void RefreshMeter()
        {
            if (machine == null) return;
            int bytes = machine.EstimateBundleBytes();
            int max   = machine.MaxBundleBytesPublic;
            double frac = max > 0 ? Math.Min(1.0, (double)bytes / max) : 0;

            MeterText.Text = $"{bytes} / {max} bytes · {machine.SelectedParamCount} params";
            MeterFill.SetFillWidthLater(this, frac);
            MeterFill.Fill = bytes > max ? RedBrush : (bytes > 1200 ? AmberBrush : GreenBrush);
            MeterText.Foreground = bytes > max ? RedBrush : (bytes > 1200 ? AmberBrush : MutedBrush);
        }

        void FlashMeterFull()
        {
            MeterFill.Fill = RedBrush;
            MeterText.Foreground = RedBrush;
            MeterText.Text = $"frame full — {machine.MaxBundleBytesPublic} bytes · remove a param to add another";
        }

        void RefreshSummary()
        {
            if (machine == null) return;
            Summary.Text = $"{machine.SelectedMachineCount} of {PedalOscDataMachine.MaxMachines} machines · "
                         + $"{machine.SelectedParamCount} params";
        }

        void RefreshDest()
        {
            // Destination lives in parameters (Dst IP 1-4, Port +) edited from the rack; show it read-only.
            DestText.Text = "Destination: set Dst IP 1–4 and Port + in the parameter rack · saves with the song";
        }
    }

    // The meter fill width depends on the container width, which is not known until layout. This tiny
    // extension defers the width set to the next render tick so the bar sizes correctly on first show
    // and on resize without a Grid/ActualWidth binding.
    static class MeterExt
    {
        public static void SetFillWidthLater(this System.Windows.Shapes.Rectangle rect, FrameworkElement host, double frac)
        {
            host.Dispatcher.BeginInvoke(new Action(() =>
            {
                var parent = rect.Parent as FrameworkElement;
                double w = parent?.ActualWidth ?? 0;
                rect.Width = Math.Max(0, w * frac);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }
}
