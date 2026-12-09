using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AkvrLauncher
{
    internal sealed class SettingsPage : Grid, IPage
    {
        readonly MainWindow _w;
        readonly StackPanel _vr = new StackPanel();
        readonly StackPanel _features = new StackPanel();
        readonly StackPanel _launcher = new StackPanel();
        readonly TextBlock _vrNote = Ui.Dim("");
        ModSettings _ms;
        bool _dirty, _locked, _loading;
        Button _save, _revert, _tested;

        public SettingsPage(MainWindow w)
        {
            _w = w;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftStack = new StackPanel();
            leftStack.Children.Add(_vr);
            leftStack.Children.Add(Ui.Rule(10, 16));
            leftStack.Children.Add(_features);
            Children.Add(new HudFrame { Caption = "VR settings", Child = Ui.Scroll(leftStack) });

            var right = new HudFrame { Caption = "Launcher", Child = Ui.Scroll(_launcher) };
            Grid.SetColumn(right, 2);
            Children.Add(right);
            BuildLauncher();
        }

        public void OnShown() => Reload();

        public void SetBusy(bool b)
        {
            _locked = b || _w.GameRunning;
            Reload();
        }

        public void Reload()
        {
            if (_dirty) return;   // keep unsaved edits while the page is open
            _loading = true;
            try { BuildVr(); BuildFeatures(); }
            finally { _loading = false; }
        }

        void BuildVr()
        {
            _vr.Children.Clear();
            var g = _w.Env?.Game;
            if (g == null || !(_w.Env?.Mod.Installed ?? false))
            {
                _vr.Children.Add(Ui.Dim("Install the mod first: its settings live in the game folder (akvr_settings.ini)."));
                return;
            }
            _ms = new ModSettings(g.Win64);
            if (!_ms.Exists)
            {
                _vr.Children.Add(Ui.Dim("akvr_settings.ini is not there yet. The mod writes it the first time the game runs in VR."));
                return;
            }
            bool locked = _locked || ProcUtil.IsRunning(AppInfo.GameProcess);
            _vrNote.Text = locked
                ? "The game is running: change these in the in-game AKVR panel, or here once the game is closed."
                : "Saved into akvr_settings.ini in the game folder. Most of these are also in the in-game AKVR panel.";
            _vrNote.Foreground = Theme.B(locked ? Theme.Warn : Theme.TextDim);
            _vrNote.Margin = new Thickness(0, 0, 0, 16);
            _vr.Children.Add(_vrNote);

            var content = new StackPanel { IsEnabled = !locked };
            content.Children.Add(Label("Rendering", "Native stereo looks best. Fast (RECON) trades some quality for frame rate. Mono is for testing."));
            content.Children.Add(Ui.Choices(ModSettings.RenderNames, _ms.Render, i => { _ms.Render = i; Dirty(); }, "render"));
            content.Children.Add(Label("NVIDIA DLSS", "Balanced is the tested setting. Off on cards without DLSS."));
            content.Children.Add(Ui.Choices(ModSettings.DlssNames, _ms.Dlss, i => { _ms.Dlss = i; Dirty(); }, "dlss"));

            content.Children.Add(Label("World scale", "How big Gotham feels. Lower makes the world bigger around you."));
            var scaleRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            scaleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            scaleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            scaleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var slider = new Slider { Minimum = ModSettings.WorldScaleMin, Maximum = ModSettings.WorldScaleMax, Value = _ms.WorldScale, SmallChange = 0.01, LargeChange = 0.05, Style = Theme.Style("HudSlider"), VerticalAlignment = VerticalAlignment.Center };
            var val = Ui.Text(_ms.WorldScale.ToString("0.00", CultureInfo.InvariantCulture), 14, Theme.B(Theme.AccentLight), FontWeights.SemiBold, true);
            val.VerticalAlignment = VerticalAlignment.Center; val.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(val, 1);
            slider.ValueChanged += (s, e) =>
            {
                double v = Math.Round(e.NewValue, 3);
                val.Text = v.ToString("0.00", CultureInfo.InvariantCulture);
                if (_loading) return;
                _ms.WorldScale = (float)v;
                Dirty();
            };
            var reset = Ui.Button("Default", (s, e) => slider.Value = ModSettings.WorldScaleDefault, "HudButtonSmall", "The tested world scale (0.89)");
            reset.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(reset, 2);
            scaleRow.Children.Add(slider); scaleRow.Children.Add(val); scaleRow.Children.Add(reset);
            content.Children.Add(scaleRow);

            content.Children.Add(Ui.Switch("First person", "The camera at Batman's head (what the mod is tuned for). Off uses the game's own third-person camera.", _ms.FirstPerson, on => { _ms.FirstPerson = on; Dirty(); }));

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            _save = Ui.Button("Save", (s, e) => Save(), "HudButtonPrimary");
            _save.IsEnabled = _dirty;
            _revert = Ui.Button("Undo changes", (s, e) => { _dirty = false; Reload(); }, "HudButton");
            _revert.Margin = new Thickness(10, 0, 0, 0);
            _revert.IsEnabled = _dirty;
            row.Children.Add(_save); row.Children.Add(_revert);
            string tested = Path.Combine(AppInfo.DataDir, "tested_akvr_settings.ini");
            _tested = Ui.Button("Reset to tested setup", (s, e) => ResetTested(tested), "HudButton", "Put back every VR setting the mod was tested with (your old file is kept as a backup)");
            _tested.Margin = new Thickness(10, 0, 0, 0);
            _tested.IsEnabled = File.Exists(tested);
            row.Children.Add(_tested);
            content.Children.Add(row);
            _vr.Children.Add(content);
        }

        void BuildFeatures()
        {
            _features.Children.Clear();
            var g = _w.Env?.Game;
            if (g == null || !(_w.Env?.Mod.Installed ?? false)) return;
            _features.Children.Add(Ui.Section("Features", "Switch parts of the mod on or off. They take effect the next time the game starts."));
            bool locked = _locked || ProcUtil.IsRunning(AppInfo.GameProcess);
            foreach (var m in MarkerToggle.All)
            {
                var sw = Ui.Switch(m.Title, m.Detail, m.IsOn(g.Win64), on =>
                {
                    if (_loading) return;
                    try { m.Set(g.Win64, on); Log.Info($"feature '{m.Title}' {(on ? "on" : "off")}"); }
                    catch (Exception e) { HudDialog.Show(_w, m.Title, e.Message, "OK"); }
                });
                sw.IsEnabled = !locked;
                _features.Children.Add(sw);
            }
        }

        static FrameworkElement Label(string title, string note)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(Ui.Text(title, 13.5, null, FontWeights.SemiBold));
            if (note != null) { var n = Ui.Dim(note); n.Margin = new Thickness(0, 2, 0, 0); sp.Children.Add(n); }
            return sp;
        }

        void Dirty()
        {
            if (_loading) return;
            _dirty = true;
            if (_save != null) _save.IsEnabled = true;
            if (_revert != null) _revert.IsEnabled = true;
        }

        void Save()
        {
            try
            {
                _ms.Save();
                _dirty = false;
                Reload();
                _w.Play.SetStage("VR settings saved.");
            }
            catch (Exception e) { HudDialog.Show(_w, "VR settings", e.Message, "OK"); }
        }

        void ResetTested(string tested)
        {
            var g = _w.Env?.Game;
            if (g == null) return;
            if (HudDialog.Show(_w, "Reset VR settings", "Replace akvr_settings.ini with the tested setup from the last install? Your current file is kept as akvr_settings.ini.launcher-bak.", "Reset", "Cancel") != 0) return;
            try
            {
                if (ProcUtil.IsRunning(AppInfo.GameProcess)) throw new InvalidOperationException("Close the game first.");
                string cur = Path.Combine(g.Win64, "akvr_settings.ini");
                if (File.Exists(cur)) File.Copy(cur, cur + ".launcher-bak", true);
                File.Copy(tested, cur, true);
                Log.Info("akvr_settings.ini reset to the tested setup");
                _dirty = false;
                Reload();
            }
            catch (Exception e) { HudDialog.Show(_w, "Reset VR settings", e.Message, "OK"); }
        }

        void BuildLauncher()
        {
            _launcher.Children.Clear();
            _launcher.Children.Add(DirectShortcutBlock());
            _launcher.Children.Add(Ui.Rule(10, 14));
            _launcher.Children.Add(Ui.Switch("Start Steam for me", "The game needs Steam running and signed in. Play starts it if it isn't.", Prefs.Flag(Prefs.StartSteam), on => Prefs.SetFlag(Prefs.StartSteam, on)));
            _launcher.Children.Add(Ui.Switch("Start Virtual Desktop Streamer for me", "When Virtual Desktop is your runtime and its streamer isn't running.", Prefs.Flag(Prefs.StartVrApp), on => Prefs.SetFlag(Prefs.StartVrApp, on)));
            _launcher.Children.Add(Ui.Switch("Check for the headset before starting", "Asks your VR runtime for the headset first, so you know before the game loads.", Prefs.Flag(Prefs.HeadsetCheck), on => Prefs.SetFlag(Prefs.HeadsetCheck, on)));
            _launcher.Children.Add(Ui.Switch("Try again if the game crashes while starting", "One automatic restart when the game crashes in its first 90 seconds.", Prefs.Flag(Prefs.AutoRetry), on => Prefs.SetFlag(Prefs.AutoRetry, on)));
            _launcher.Children.Add(Ui.Switch("Tell me if the VR arms didn't start", "Reads the mod's log after you play and offers a restart if the arm IK never came up.", Prefs.Flag(Prefs.IkCheck), on => Prefs.SetFlag(Prefs.IkCheck, on)));
            _launcher.Children.Add(Ui.Switch("Close the launcher after a normal exit", "When started from the desktop Play shortcut. Crashes always keep it open with the report.", Prefs.Flag(Prefs.CloseAfterPlay), on => Prefs.SetFlag(Prefs.CloseAfterPlay, on)));

            var lbl = Ui.Text("While playing", 13.5, null, FontWeights.SemiBold);
            lbl.Margin = new Thickness(0, 4, 0, 2);
            _launcher.Children.Add(lbl);
            var note = Ui.Dim("Minimized is best: the launcher can then save a report if the game crashes.");
            note.Margin = new Thickness(0, 0, 0, 8);
            _launcher.Children.Add(note);
            string[] keys = { "minimize", "stay", "close" };
            int sel = Array.IndexOf(keys, Prefs.Get(Prefs.WhilePlaying));
            _launcher.Children.Add(Ui.Choices(new[] { "Minimize", "Stay open", "Close" }, sel < 0 ? 0 : sel, i => Prefs.Set(Prefs.WhilePlaying, keys[i]), "whileplaying"));

            _launcher.Children.Add(Ui.Rule(8, 14));
            _launcher.Children.Add(Ui.Switch("Developer tools", "Shows the Tools page: install from a zip, dev builds, uninstall, folders.", Prefs.Flag(Prefs.DevTools), on => { Prefs.SetFlag(Prefs.DevTools, on); _w.ApplyDevTools(); }));
        }

        /// <summary>The one-click "straight into VR" shortcut (AKVR-Launcher.exe --direct).</summary>
        FrameworkElement DirectShortcutBlock()
        {
            var sp = new StackPanel();
            sp.Children.Add(Ui.Text("Direct VR shortcut", 13.5, null, FontWeights.SemiBold));
            var d = Ui.Dim("One click straight into the game in VR: no launcher window, just a small \"starting\" card until the game is up. " +
                           "It uses the settings on this page (Steam, VR app, headset check, VR runtime, retry) and still saves logs and crash reports. " +
                           "The launcher opens only if something needs fixing.");
            d.Margin = new Thickness(0, 2, 0, 10);
            sp.Children.Add(d);

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            if (LauncherSetup.DirectExists())
            {
                var on = Ui.Text("On your desktop: \"" + AppInfo.ShortcutDirect + "\"", 12.5, Theme.B(Theme.Good), wrap: TextWrapping.Wrap);
                on.Margin = new Thickness(0, 0, 0, 8);
                sp.Children.Add(on);
                row.Children.Add(Ui.Button("Make it again", (s, e) => MakeDirect(), "HudButtonSmall", "Recreates it (for example after moving the game)"));
                var rm = Ui.Button("Remove", (s, e) => { LauncherSetup.RemoveDirect(); BuildLauncher(); }, "HudButtonSmall");
                rm.Margin = new Thickness(10, 0, 0, 0);
                row.Children.Add(rm);
            }
            else
                row.Children.Add(Ui.Button("Create desktop shortcut", (s, e) => MakeDirect(), "HudButtonPrimary"));
            sp.Children.Add(row);
            return sp;
        }

        void MakeDirect()
        {
            try
            {
                LauncherSetup.CreateDirect(_w.Env?.Game);
                BuildLauncher();
                HudDialog.Show(_w, "Direct VR shortcut",
                    "\"" + AppInfo.ShortcutDirect + "\" is on your desktop and in the Start menu.\n\nDouble-click it to go straight into the game in VR. " +
                    "Settings you change here apply to it too.", "OK");
            }
            catch (Exception e) { Log.Error("direct shortcut: " + e); HudDialog.Show(_w, "Direct VR shortcut", "Could not make the shortcut: " + e.Message, "OK"); }
        }
    }
}
