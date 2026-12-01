using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using SavitarPlayer.Services;

namespace SavitarPlayer;

/// <summary>
/// The release smoke run: builds every screen the player owns and checks the
/// things a compile cannot - that the shell lays out, that the lists are in the
/// order the rules require, that the frame-generation card is present, and that
/// the Manual calibration card's content fits inside its fixed window.
///
/// It is deliberately structural, not a click-through: no media is opened, no
/// property is written to mpv, and no setting is saved. Run it with
/// <c>SavitarPlayer.exe --smoke-test</c>; the exit code is 0 only when every
/// check passed, and the same report is written to
/// <c>%LOCALAPPDATA%\SavitarPlayer\smoke-test.txt</c>.
/// </summary>
public static class SmokeTest
{
    public static string ReportPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SavitarPlayer",
        "smoke-test.txt");

    public static (bool Ok, string Report) Run(MainWindow window)
    {
        var report = new StringBuilder();
        var failures = 0;

        report.AppendLine("Savitar Player UI smoke test");
        report.AppendLine("written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        report.AppendLine();

        void Check(string name, Func<string?> check)
        {
            try
            {
                var detail = check();
                if (detail is null)
                {
                    report.AppendLine("PASS " + name);
                    return;
                }

                failures++;
                report.AppendLine("FAIL " + name + " · " + detail);
            }
            catch (Exception ex)
            {
                failures++;
                report.AppendLine(
                    $"FAIL {name} · {ex.GetType().Name}: {ex.Message}");
                foreach (var frame in (ex.StackTrace ?? string.Empty)
                             .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                             .Take(4))
                    report.AppendLine("    " + frame.Trim());
            }
        }

        // The terms the player ships under are two files beside the exe plus the
        // full texts in licenses\, copied by the csproj rather than written by code,
        // so nothing else in the run would notice their absence: a publish that lost
        // them would pass every UI check and then be handed to a tester with no
        // licence and no notices. One item group copies all of it, so the GPL and
        // LGPL texts are as easy to lose as the notice file, and both halves are
        // checked here for that reason. The size floor is there because a zero-byte
        // or half-copied file is the same failure seen from further away
        // (2026-11-29).
        Check("Legal files ship beside the exe", () =>
        {
            const long smallest = 1024;
            var faults = new List<string>();

            // Named rather than counted: a publish can lose one text and keep the
            // rest, and a component added to licenses\ without being added to
            // NOTICE.txt is the other half of the same mistake.
            var beside = new[] { "LICENSE.txt", "NOTICE.txt" };
            var texts = new[]
            {
                "LICENSE-APACHE-2.0.txt",
                "LICENSE-GPL-2.0.txt",
                "LICENSE-LGPL-2.1.txt",
                "LICENSE-MIT-ctranslate2.txt",
                "LICENSE-MIT-whispercpp.txt",
            };

            var files = new List<(string Name, string Path)>();
            files.AddRange(beside.Select(name =>
                (name, Path.Combine(AppContext.BaseDirectory, name))));
            files.AddRange(texts.Select(name =>
                (name, Path.Combine(AppContext.BaseDirectory, "licenses", name))));

            foreach (var (name, path) in files)
            {
                if (!File.Exists(path))
                {
                    faults.Add(name + " is missing");
                    continue;
                }

                var bytes = new FileInfo(path).Length;
                if (bytes < smallest)
                    faults.Add($"{name} is {bytes} B");
                else
                    report.AppendLine($"INFO {name} {bytes} B");
            }

            return faults.Count == 0
                ? null
                : $"in {AppContext.BaseDirectory}: {string.Join(", ", faults)}";
        });

        Check("the window is shown with a real size", () =>
            window.IsLoaded && window.ActualWidth >= 480 && window.ActualHeight >= 320
                ? null
                : $"loaded={window.IsLoaded} size={window.ActualWidth:0}x{window.ActualHeight:0}");

        // The sidebar is built on first use, so the run builds it here and the
        // checks below read the cards it owns.
        var sidebar = window.EnsureSidebar();

        Check("every sidebar interaction is wired to a handler", () =>
        {
            var unhandled = typeof(SidebarView)
                .GetEvents(System.Reflection.BindingFlags.Instance
                           | System.Reflection.BindingFlags.Public
                           | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(e => e.EventHandlerType is not null)
                .Where(e =>
                {
                    var field = typeof(SidebarView).GetField(e.Name,
                        System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic);
                    return field?.GetValue(sidebar) is not Delegate { } handler
                        || handler.GetInvocationList().Length == 0;
                })
                .Select(e => e.Name)
                .ToList();
            return unhandled.Count == 0
                ? null
                : string.Join(", ", unhandled);
        });

        // 0.60.75 shrank this box to the two real choices, Auto and Manual. The
        // DisplayHDR rows became preset chips inside the calibration card, where a
        // pair is edited; that is checked with the card below.
        Check("the capability list is Auto then Manual, and nothing else", () =>
        {
            var items = sidebar.HdrDisplayCombo.Items.OfType<ComboBoxItem>().ToList();
            if (items.Count != 2)
                return $"{items.Count} entries";
            if (items[0].Tag is not HdrDisplayProfile.Auto)
                return "the first entry is not Auto";
            if (items[1].Tag is not HdrDisplayProfile.Manual)
                return "Manual is not directly under Auto";
            return null;
        });

        Check("the HDR mode list offers Dynamic and Off", () =>
        {
            var items = sidebar.HdrModeCombo.Items.OfType<ComboBoxItem>().ToList();
            return items.Count == 2 &&
                   items.All(item => item.Content is string text && text.Length > 0)
                ? null
                : $"{items.Count} entries";
        });

        Check("the frame-generation card is built", () =>
            sidebar.FrameGenOffButton is not null &&
            sidebar.FrameGenSvpFlowButton is not null &&
            sidebar.FrameGenAdvancedButton is not null &&
            sidebar.TuningControls is not null
                ? null
                : "a frame-generation control is missing");

        Check("the compute pack row is consistent", () =>
        {
            // The row is the only card whose visibility is a fact about the
            // machine (a GPU with no published pack keeps it hidden), so the
            // check is about the two states agreeing, not about it showing.
            var card = sidebar.ComputePackCard;
            report.AppendLine(
                $"INFO compute pack row {card.Visibility.ToString().ToLowerInvariant()} · " +
                $"{sidebar.ComputePackStatusText.Text} · " +
                $"{sidebar.ComputePackSizeText.Text} · " +
                $"button {sidebar.ComputePackButton.Visibility.ToString().ToLowerInvariant()}");
            if (card.Visibility != Visibility.Visible)
                return null;
            if (string.IsNullOrWhiteSpace(sidebar.ComputePackStatusText.Text))
                return "the row is shown with no status line";
            var button = sidebar.ComputePackButton;
            if (button.Visibility == Visibility.Visible)
            {
                if (button.Content is not string label ||
                    !label.StartsWith("Download", StringComparison.Ordinal))
                    return "the download button is shown with no label";
            }

            return null;
        });

        Check("the engine row offers the engine the pack provides", () =>
        {
            // Same shape as the pack row: the row's visibility is a fact about
            // this machine, so the check is that the two states agree. A pack is
            // installed here only when one was downloaded or copied in.
            var row = sidebar.FrameEngineRow;
            report.AppendLine(
                $"INFO engine row {row.Visibility.ToString().ToLowerInvariant()} · " +
                $"{sidebar.FrameEngineTorchButton.Content} · " +
                $"{sidebar.FrameEngineStatusText.Text}");
            if (row.Visibility != Visibility.Visible)
                return null;
            if (sidebar.FrameEngineTorchButton.Content is not string label ||
                string.IsNullOrWhiteSpace(label))
                return "the engine row is shown with no engine label";
            if (sidebar.FrameEngineVulkanButton.Content is not "Vulkan")
                return "the engine row is shown without the Vulkan fallback";
            if (string.IsNullOrWhiteSpace(sidebar.FrameEngineStatusText.Text))
                return "the engine row is shown with no status line";

            return null;
        });

        Check("the sidebar hosts its cards", () =>
            sidebar.Root.Child is not null && window.IsSidebarHosted
                ? null
                : "the sidebar is empty or not placed in the flyout");

        Check("the calibration card lays out inside its window", () =>
        {
            var card = new DisplayCalibrationWindow(465, 0.2);
            try
            {
                card.Show();
                card.UpdateLayout();

                // What the scroller has to scroll is the only honest measure: the
                // body stretches to whatever room it is given (it read 1 px short
                // of the viewport at every window height), so a DesiredSize pass
                // only echoed the window back. ScrollableHeight is what the card
                // cannot show without scrolling.
                card.BodyScroll.UpdateLayout();
                var scrollable = card.BodyScroll.ScrollableHeight;
                report.AppendLine($"INFO ramp card {card.RampCard.ActualHeight:0.#} px " +
                    $"(floor {CalibrationFit.MinRampCard:0})");
                report.AppendLine(
                    $"INFO calibration card scrolls {scrollable:0.#} px " +
                    $"(body {card.BodyScroll.ExtentHeight:0} px in " +
                    $"{card.BodyScroll.ViewportHeight:0} px)");

                if (card.ShadowRamp.Children.Count != 8 ||
                    card.PeakRamp.Children.Count != 8)
                {
                    return $"ramps {card.ShadowRamp.Children.Count}/" +
                           $"{card.PeakRamp.Children.Count}";
                }

                if (Math.Abs(card.PeakNits - 465) > 0.5 ||
                    Math.Abs(card.BlackNits - 0.2) > 1e-4)
                {
                    return $"pair {card.PeakNits}/{card.BlackNits:0.####}";
                }

                // Both lines are translated, so they are checked for the numbers
                // the card promises rather than for an English phrase.
                if (card.ResolvedText.Text.Count(c => c == '·') < 3)
                    return $"the resolved line is {card.ResolvedText.Text}";
                if (!card.PipelineCheckText.Text.Contains("1023", StringComparison.Ordinal))
                    return "the pipeline check is missing";

                // The DisplayHDR rows live here now - one chip per certification
                // entry, the OLED infinite-contrast pair and the named compressed
                // pair - so the box above can stay two entries long.
                var expectedPresets = HdrTiers.All.Length + 2;
                if (card.PresetRow.Children.Count != expectedPresets)
                {
                    return $"preset chips {card.PresetRow.Children.Count} " +
                           $"of {expectedPresets}";
                }

                // 2026-12-01: the card says where its floor came from, what the
                // panel itself declares, and why a peak is being held up; the
                // chips row names the compressed pair instead of leaving it to be
                // rediscovered.
                // The wording is translated, so these check the shape the card
                // promises (a number in nit and a bracketed source) rather than an
                // English phrase.
                var floor = card.FloorText.Text;
                if (!floor.Contains("0.2", StringComparison.Ordinal) ||
                    !(floor.Contains(')') || floor.Contains('）')))
                {
                    return $"the floor line is {floor}";
                }
                var lastChip = card.PresetRow.Children.OfType<Button>().LastOrDefault();
                if (lastChip?.Content is not string name || name.Length == 0)
                    return "the compressed chip is missing";

                // The lines themselves, so a run leaves what the card says on
                // record instead of only "it laid out".
                report.AppendLine($"INFO resolved: {card.ResolvedText.Text}");
                report.AppendLine($"INFO {card.FloorText.Text}");
                report.AppendLine($"INFO headroom: {card.HeadroomText.Text}" +
                    (card.HeadroomText.Visibility == Visibility.Visible ? " [shown]" : " [hidden]"));
                report.AppendLine("INFO chips: " + string.Join(" / ",
                    card.PresetRow.Children.OfType<Button>().Select(c => c.Content as string)));

                // The compressed chip, pressed for real: what pair it fills in, and
                // the hint the card then shows.
                lastChip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (Math.Abs(card.PeakNits - 100) > 0.5 || card.BlackNits > 0)
                {
                    return $"the compressed chip set {card.PeakNits}/{card.BlackNits:0.####}";
                }
                report.AppendLine($"INFO after compressed: {card.ResolvedText.Text}");
                report.AppendLine($"INFO headroom now: {card.HeadroomText.Text}" +
                    (card.HeadroomText.Visibility == Visibility.Visible ? " [shown]" : " [hidden]"));
                if (card.HeadroomText.Visibility != Visibility.Visible)
                    return "the headroom hint is hidden at a peak near the white";

                // The row the hint just took has to come out of the ramps, or the
                // card scrolls by exactly that row.
                card.UpdateLayout();
                var withHint = card.BodyScroll.ScrollableHeight;
                report.AppendLine($"INFO with the headroom line: scrolls {withHint:0.#} px " +
                    $"(ramp {card.RampCard.ActualHeight:0.#} px)");
                if (withHint > 0.5)
                    return $"the body scrolls by {withHint:0} px with the headroom line";

                var live = DisplayHdrService.Current();
                var liveAuto = DisplayHdrService.ResolveCapability(HdrDisplayProfile.Auto, 0, 0, live);
                report.AppendLine($"INFO display {live.Describe()} · {live.DescribePanel()}");
                report.AppendLine("INFO auto on this desktop: floor " +
                    $"{liveAuto.BlackNits:0.####} nit ({DisplayHdrService.FloorSource(liveAuto)}), " +
                    $"peak {liveAuto.PeakNits:0} nit, white {liveAuto.SdrWhiteNits:0} nit");

                // Every pack has to fit without scrolling: the ramps give way to the
                // body's sentences, and a language whose text needs more lines than
                // the ramps can yield is a defect in the fit, not a fact of it.
                return scrollable <= 0.5
                    ? null
                    : $"the body scrolls by {scrollable:0} px";
            }
            finally
            {
                card.Close();
            }
        });

        Check("the preferences card carries the playback switches", () =>
        {
            var prefs = new PreferencesWindow(window);
            try
            {
                prefs.Show();
                prefs.PlaybackTabButton.RaiseEvent(
                    new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                prefs.UpdateLayout();

                if (prefs.PlaybackPanel.Visibility != Visibility.Visible)
                    return "the playback tab did not open";

                if (prefs.MultiInstanceToggle.IsChecked != window.Settings.AllowMultipleInstances)
                    return "the instance switch does not show the setting";

                // The sentence is translated, so it is checked for the number it
                // promises ("12 of 54 …") rather than for an English word.
                if (!prefs.VideoTypesText.Text.Any(char.IsDigit) ||
                    !prefs.PhotoTypesText.Text.Any(char.IsDigit))
                {
                    return $"the counts read {prefs.VideoTypesText.Text} / {prefs.PhotoTypesText.Text}";
                }

                // A switch has to reach the setting it names, and back.
                var before = window.Settings.PauseWhenUnfocused;
                prefs.FocusPauseToggle.IsChecked = !before;
                if (window.Settings.PauseWhenUnfocused == before)
                    return "the focus switch does not reach the setting";
                prefs.FocusPauseToggle.IsChecked = before;

                report.AppendLine($"INFO file types: {prefs.VideoTypesText.Text} · {prefs.PhotoTypesText.Text}");
                return null;
            }
            finally
            {
                prefs.Close();
            }
        });

        Check("the file types are declared to the shell", () =>
        {
            // The same call the Preferences button makes, minus the shell's modal
            // list: this writes the per-user keys a default handler needs, and
            // reads back what Windows says is in force.
            FileTypesService.Register();

            using var associations = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\SavitarPlayer\Capabilities\FileAssociations");
            if (associations?.GetValue(".mkv") as string != "SavitarPlayer.Video")
                return "no video handler for .mkv";
            if (associations?.GetValue(".jpg") as string != "SavitarPlayer.Photo")
                return "no photo handler for .jpg";

            using var registered = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\RegisteredApplications");
            if (registered?.GetValue(FileTypesService.AppName) is not string capabilities || capabilities.Length == 0)
                return "the player is not in RegisteredApplications";

            report.AppendLine($"INFO file types on this PC: {FileTypesService.CountDefault(false)} of " +
                $"{FileTypesService.Extensions(false).Count} video, {FileTypesService.CountDefault(true)} of " +
                $"{FileTypesService.Extensions(true).Count} photo");
            return null;
        });

        report.AppendLine();
        report.AppendLine(failures == 0
            ? "RESULT pass"
            : $"RESULT fail ({failures} check{(failures == 1 ? "" : "s")})");
        return (failures == 0, report.ToString());
    }
}
