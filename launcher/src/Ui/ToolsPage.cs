using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AkvrLauncher
{
    /// <summary>For testers and developers: install sources, repair, uninstall, shortcuts, folders, diagnostics.</summary>
    internal sealed class ToolsPage : Grid, IPage
    {
        readonly MainWindow _w;
        readonly StackPanel _left = new StackPanel();
        readonly StackPanel _right = new StackPanel();
        readonly TextBlock _out = Ui.Text("", 12, Theme.B(Theme.TextDim));

        public ToolsPage(MainWindow w)
        {
            _w = w;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Children.Add(new HudFrame { Caption = "Mod", Child = Ui.Scroll(_left) });
            var r = new HudFrame { Caption = "Diagnostics", Child = Ui.Scroll(_right) };
            Grid.SetColumn(r, 2);
            Children.Add(r);
            Render();
        }

        public void OnShown() => Render();

        public void SetBusy(bool b)
        {
            foreach (var btn in _left.Children.OfType<Panel>().SelectMany(p => p.Children.OfType<Button>()).Concat(_left.Children.OfType<Button>()))
                btn.IsEnabled = !b;
        }

        static FrameworkElement Row(params Button[] buttons)
        {
            var wp = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
            foreach (var b in buttons) { b.Margin = new Thickness(0, 0, 8, 8); wp.Children.Add(b); }
            return wp;
        }

        public void Render()
        {
            var env = _w.Env;
            _left.Children.Clear();
            _left.Children.Add(Ui.Section("Install or update", "From a downloaded package (zip or folder), the latest release, or the latest dev build."));
            _left.Children.Add(Row(Ui.Button("Install / update…", (s, e) => _w.ShowInstall(false), "HudButtonPrimary")));

            _left.Children.Add(Ui.Section("Shortcuts", "\"" + AppInfo.ShortcutPlay + "\" checks everything and starts the game; \"" + AppInfo.ShortcutLauncher + "\" opens this window."));
            _left.Children.Add(Row(Ui.Button("Make desktop shortcuts", (s, e) =>
            {
                if (env?.Game == null) return;
                LauncherSetup.Apply(env.Game, l => Log.Info("shortcuts: " + l));
                _ = _w.RefreshAsync();
                HudDialog.Show(_w, "Shortcuts", "Desktop and Start menu shortcuts now start the launcher.", "OK");
            })));

            _left.Children.Add(Ui.Section("Remove", "Runs the mod's own uninstaller: puts your files and graphics settings back."));
            var un = Ui.Button("Uninstall AKVR…", async (s, e) => await Uninstall(), "HudButtonDanger");
            un.IsEnabled = env?.Mod.Installed == true || env?.Mod.AnyPart == true;
            _left.Children.Add(Row(un));

            _right.Children.Clear();
            _right.Children.Add(Ui.Section("Folders"));
            _right.Children.Add(Row(
                Ui.Button("Game folder", (s, e) => { if (env?.Game != null) FileUtil.OpenFolder(env.Game.Win64); }, "HudButtonSmall"),
                Ui.Button("Engine logs", (s, e) => { if (env?.Game != null) FileUtil.OpenFolder(env.Game.LogsDir); }, "HudButtonSmall"),
                Ui.Button("Reports", (s, e) => FileUtil.OpenFolder(AppInfo.ReportsDir), "HudButtonSmall"),
                Ui.Button("Launcher data", (s, e) => FileUtil.OpenFolder(AppInfo.DataDir), "HudButtonSmall")));
            _right.Children.Add(Ui.Section("Checks"));
            _right.Children.Add(Row(
                Ui.Button("Headset check", async (s, e) => { await _w.CheckHeadsetAsync(); Render(); }, "HudButtonSmall"),
                Ui.Button("Environment report", (s, e) => SaveEnv(), "HudButtonSmall", "Everything the launcher detected, as a text file")));

            _right.Children.Add(Ui.Section("This PC"));
            var info = new System.Text.StringBuilder();
            info.AppendLine("Windows: " + SystemInfo.OsText());
            info.AppendLine("GPU: " + SystemInfo.GpuText());
            info.AppendLine("C++ runtime: " + (env?.Vc?.ToString() ?? "?"));
            if (env != null)
            {
                info.AppendLine("OpenXR runtimes: " + string.Join(", ", env.Runtimes.Select(rt => rt.Display + (rt.IsSystemActive ? " (active)" : ""))));
                if (VrRuntimes.EnvOverride != null) info.AppendLine("XR_RUNTIME_JSON is set for your account: " + VrRuntimes.EnvOverride);
                if (_w.LastProbe != null) info.AppendLine("Headset check: " + _w.LastProbe.Outcome + " · " + _w.LastProbe.Summary + (string.IsNullOrEmpty(_w.LastProbe.RuntimeName) ? "" : " · " + _w.LastProbe.RuntimeName) + $" · {_w.LastProbe.Ms} ms");
                if (env.Game != null)
                {
                    var m = env.Mod;
                    info.AppendLine($"Mod files: runtime {m.RuntimeFile ?? "-"}, native {(m.Native ? "yes" : "no")}, ASI loader {(m.Ual ? "yes" : "no")}, BmSDK {(m.BmSdkHost && m.BmSdk ? "yes" : "no")}, scripts {m.Scripts}, DLSS {(m.Dlss ? "yes" : "no")}");
                    if (m.HasRecord) info.AppendLine($"Installed by the launcher: {m.RecordSource} {m.RecordCommit} ({m.RecordWhen})");
                }
            }
            _out.Text = info.ToString().TrimEnd();
            _out.FontFamily = Theme.Mono;
            _out.FontSize = 11.5;
            if (_out.Parent is Panel p) p.Children.Remove(_out);
            _right.Children.Add(_out);
        }

        async Task Uninstall()
        {
            var env = _w.Env;
            if (env?.Game == null) return;
            if (HudDialog.Show(_w, "Uninstall AKVR", "Remove the VR mod from the game and put your original files and graphics settings back?\n\nYour saved games are not touched.", "Uninstall", "Cancel") != 0) return;
            var lines = new System.Text.StringBuilder();
            bool ok = await _w.RunToolAsync("Uninstall", async (say, ct) => await ModInstaller.UninstallAsync(env.Game, l => { lines.AppendLine(l); say(l); }, ct));
            bool inGameFolder = string.Equals(System.IO.Path.GetFullPath(AppInfo.ExePath), System.IO.Path.GetFullPath(LauncherSetup.InstalledExe(env.Game)), StringComparison.OrdinalIgnoreCase);
            HudDialog.Show(_w, "Uninstall AKVR", !ok ? "The uninstaller stopped. Its output is in the launcher log (Logs page)."
                : inGameFolder ? "AKVR was removed. This launcher removes itself from the game folder when you close it.\n\nTo install again later, run Install-AKVR.bat from the AKVR download."
                : "AKVR was removed. You can install it again from here any time.", "OK");
        }

        void SaveEnv()
        {
            string file = Path.Combine(AppInfo.ReportsDir, "environment_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            File.WriteAllText(file, SelfTest.Describe(_w.Env, _w.LastProbe));
            FileUtil.OpenFolder(file);
        }
    }
}
