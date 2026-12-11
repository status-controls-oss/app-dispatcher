using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AppDispatcher.Core;
using Microsoft.Win32;

namespace AppDispatcher.Settings;

public partial class SettingsWindow : Window
{
    sealed record ExtensionRow(ExtensionRule Rule, string Display);

    /// <summary>A browser in the picker, or an added one whose program is missing, which has no target.</summary>
    sealed record BrowserRow(string Display, BrowserTarget? Target, CustomBrowser? Custom);

    const string ProgramNotAllowed = "Choose an .exe program by its full path. Scripts such as .cmd and .bat files, and programs that run commands such as cmd.exe, PowerShell and Windows Terminal, aren't allowed because a link or file name could run commands through them.";

    readonly AppConfig _config = AppConfig.Load();
    readonly string _pickerExe = Path.Combine(AppContext.BaseDirectory, "AppDispatcher.exe");
    List<CustomBrowser> _detectedBrowsers = new();
    readonly Dictionary<string, List<FileTarget>> _fileHandlers = new(StringComparer.OrdinalIgnoreCase);
    bool _loadingDefaultLink;

    static SettingsWindow()
    {
        // Help should appear promptly and stay long enough to read; the defaults are slower and only 5 seconds.
        ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(300));
        ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(30000));
    }

    public SettingsWindow()
    {
        InitializeComponent();
        var version = typeof(SettingsWindow).Assembly.GetName().Version;
        VersionText.Text = version == null ? "" : $"Version {version.ToString(3)}";
        CatalogCombo.ItemsSource = EditorCatalog.Discover();
        CatalogCombo.SelectedIndex = 0;
        DetectBrowsers();
        RefreshBrowsers();
        RefreshRules();
        RefreshExtensions(_config.Extensions.FirstOrDefault());
        RefreshStatus();
        RecordDefaultsCheck.IsChecked = _config.RecordPreviousDefaults == true;
        ContentRendered += (_, _) =>
        {
            if (_config.RecordPreviousDefaults == null) AskAboutRecording();
            // Also catches types added before 0.1.4 that the user hasn't switched to App Dispatcher yet.
            SnapshotDefaults(_config.Extensions.Select(x => x.Extension));
        };
    }

    /// <summary>The prompt, for the installer and for Settings' first run.</summary>
    public const string RecordingQuestion =
        "Remember which app opens each of your file types and links now, before you switch them to App Dispatcher?\n\n" +
        "Windows doesn't let apps choose default apps, so if you later unregister or uninstall App Dispatcher, " +
        "you'll need to choose them again yourself. With this on, it can tell you which ones they were.\n\n" +
        "This is kept only in your settings file on this PC, and never sent anywhere. You can change it on the Windows setup tab.";

    void AskAboutRecording()
    {
        var answer = MessageBox.Show(this, RecordingQuestion, "App Dispatcher", MessageBoxButton.YesNo, MessageBoxImage.Question);
        SetRecording(answer == MessageBoxResult.Yes);
    }

    void RecordDefaults_Click(object s, RoutedEventArgs e)
    {
        SetRecording(RecordDefaultsCheck.IsChecked == true);
        SnapshotDefaults(_config.Extensions.Select(x => x.Extension));
    }

    void SetRecording(bool on)
    {
        _config.RecordPreviousDefaults = on;
        if (!on) _config.PreviousDefaults.Clear();
        RecordDefaultsCheck.IsChecked = on;
        Guarded(_config.Save);
    }

    ExtensionRule? SelectedRule => (ExtensionList.SelectedItem as ExtensionRow)?.Rule;

    // ---- Registration ----

    bool IsRegistered => Registration.IsRegistered(_pickerExe);

    void RefreshStatus()
    {
        if (!File.Exists(_pickerExe))
            StatusText.Text = $"The picker isn't next to this app: {_pickerExe}";
        else if (!IsRegistered)
            StatusText.Text = "Not registered yet.";
        else
        {
            string Named(SetupState state) => string.Join(", ", _config.Extensions.Where(x => StateOf(x) == state).Select(x => x.Extension));
            var noApps = Named(SetupState.NoApps);
            var notDefault = new[] { Named(SetupState.NotDefault), Registration.IsDefaultForLinks() ? "" : "HTTP and HTTPS" }
                .Where(n => n.Length > 0);
            var toChoose = string.Join(", ", notDefault);
            StatusText.Text = noApps.Length + toChoose.Length == 0
                ? "Registered, and the default for every file type and for links."
                : "Registered." +
                  (noApps.Length > 0 ? $" Needs apps: {noApps}." : "") +
                  (toChoose.Length > 0 ? $" Still to choose in Windows Default Apps: {toChoose}." : "");
        }
        RefreshLinkGuide();
    }

    SetupState StateOf(ExtensionRule rule) =>
        SetupGuide.StateOf(IsRegistered, rule.Targets.Count, Registration.IsDefaultFor(rule.Extension));

    void RefreshGuide()
    {
        if (SelectedRule is { } rule)
        {
            var state = StateOf(rule);
            ShowGuide(GuideBanner, GuideText, GuideRegisterButton, GuideButton, SetupGuide.Message(rule.Extension, state, rule.Targets.Count), state);
        }
        else ShowGuide(GuideBanner, GuideText, GuideRegisterButton, GuideButton, "Select a file type, or add one on the left.", null);
    }

    void RefreshLinkGuide()
    {
        var chosen = DefaultLinkCombo.SelectedItem as BrowserTarget;
        // The list is the browsers plus its "Show the picker" entry.
        var state = SetupGuide.StateOf(IsRegistered, Math.Max(0, DefaultLinkCombo.Items.Count - 1), Registration.IsDefaultForLinks());
        var message = SetupGuide.LinkMessage(state, chosen == null || chosen.Browser == Rule.ShowPicker ? null : chosen.Display);
        ShowGuide(LinkGuideBanner, LinkGuideText, LinkGuideRegisterButton, LinkGuideButton, message, state);
    }

    static void ShowGuide(Border banner, TextBlock text, Button register, Button defaultApps, string message, SetupState? state)
    {
        text.Text = message;
        register.Visibility = state == SetupState.NotRegistered ? Visibility.Visible : Visibility.Collapsed;
        defaultApps.Visibility = state == SetupState.NotDefault ? Visibility.Visible : Visibility.Collapsed;
        banner.Background = new SolidColorBrush(state == SetupState.Ready ? Color.FromRgb(0xDF, 0xF6, 0xDD) : Color.FromRgb(0xFF, 0xF4, 0xCE));
    }

    /// <summary>Picks up a default chosen in Windows as soon as the user comes back here.</summary>
    void Window_Activated(object? s, EventArgs e) => RefreshFromWindows();

    void RefreshFromWindows()
    {
        var target = TargetList.SelectedItem as FileTarget;
        _fileHandlers.Clear(); // An app may have been installed in the meantime.
        RefreshExtensions(SelectedRule);
        RefreshTargets(target);
    }

    void Register_Click(object s, RoutedEventArgs e) => Guarded(() =>
    {
        SnapshotDefaults(_config.Extensions.Select(x => x.Extension));
        Registration.Sync(_pickerExe, _config.Extensions);
        Shortcut.Create(Shortcut.StartMenuPath, Environment.ProcessPath!, "Choose which apps App Dispatcher offers for files and links.");
    });

    void Unregister_Click(object s, RoutedEventArgs e) => Guarded(() =>
    {
        var lines = Registration.RestoreLines(_config);
        Registration.Unregister();
        Shortcut.Delete(Shortcut.StartMenuPath);
        if (lines.Count == 0) return;

        var list = string.Join("\n", lines.Select(l => "•  " + l));
        var answer = MessageBox.Show(this,
            $"App Dispatcher is unregistered. Windows was sending these to it:\n\n{list}\n\n" +
            "Windows will ask which app to use the next time you open one, or you can choose them again in Default Apps. Open Windows Default Apps now?",
            "App Dispatcher", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (answer == MessageBoxResult.Yes) OpenDefaultApps();
    });

    /// <summary>Remembers each type's current app before the user switches it to App Dispatcher.</summary>
    void SnapshotDefaults(IEnumerable<string> extensions)
    {
        if (_config.RecordPreviousDefaults != true) return;
        try
        {
            if (Registration.SnapshotDefaults(_config.PreviousDefaults, extensions)) _config.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a help text depends on it, so it mustn't stop the user's change.
        }
    }

    void Refresh_Click(object s, RoutedEventArgs e)
    {
        DetectBrowsers();
        RefreshBrowsers();
        RefreshFromWindows();
    }

    void DetectBrowsers()
    {
        var alreadyListed = BrowserDiscovery.Discover(Array.Empty<CustomBrowser>(), null).Select(b => b.ExePath);
        _detectedBrowsers = BrowserCatalog.Detect(alreadyListed.Append(_pickerExe));
    }

    /// <summary>The About tab's links are fixed GitHub pages, opened in the default browser.</summary>
    void Link_RequestNavigate(object s, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    void DefaultApps_Click(object s, RoutedEventArgs e) => OpenDefaultApps();

    /// <summary>Windows has no link to a file type's own setting, so the type is copied for its search box.</summary>
    void DefaultAppsForType_Click(object s, RoutedEventArgs e)
    {
        if (SelectedRule is { } rule)
        {
            // Another app can hold the clipboard open for a moment, and the copy is only a convenience.
            try { Clipboard.SetText(rule.Extension); }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        OpenDefaultApps();
    }

    static void OpenDefaultApps() =>
        Process.Start(new ProcessStartInfo(Registration.DefaultAppsUri) { UseShellExecute = true });

    void Guarded(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show(this, ex.Message, "App Dispatcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        RefreshExtensions(SelectedRule);
    }

    /// <summary>Saves, and keeps Windows' list of file types in step once the app is registered.</summary>
    void Commit()
    {
        Guarded(() =>
        {
            _config.Save();
            if (IsRegistered) Registration.Sync(_pickerExe, _config.Extensions);
        });
    }

    // ---- File types ----

    void RefreshExtensions(ExtensionRule? select)
    {
        var rows = _config.Extensions
            .OrderBy(x => x.Extension, StringComparer.OrdinalIgnoreCase)
            .Select(x => new ExtensionRow(x, $"{x.Extension}  {SetupGuide.ListNote(StateOf(x))}".TrimEnd()))
            .ToList();
        ExtensionList.ItemsSource = rows;
        ExtensionList.SelectedItem = rows.FirstOrDefault(r => r.Rule == select);
        RefreshTargets(null);
        RefreshStatus();
    }

    void RefreshTargets(FileTarget? select)
    {
        TargetList.ItemsSource = null;
        TargetList.ItemsSource = SelectedRule?.Targets;
        TargetList.SelectedItem = select;
        RefreshHandlers();
        RefreshCopyFrom();
        RefreshGuide();
    }

    void RefreshCopyFrom()
    {
        var others = _config.Extensions
            .Where(x => x != SelectedRule && x.Targets.Count > 0)
            .OrderBy(x => x.Extension, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var any = SelectedRule != null && others.Count > 0;
        CopyFromCombo.ItemsSource = any ? others : new List<ExtensionRule> { new() { Extension = "No other file types have apps" } };
        CopyFromCombo.SelectedIndex = 0;
        CopyFromCombo.IsEnabled = any;
        CopyAppsButton.IsEnabled = any;
    }

    void CopyApps_Click(object s, RoutedEventArgs e)
    {
        if (SelectedRule is not { } rule || CopyFromCombo.SelectedItem is not ExtensionRule from || from == rule) return;
        var added = rule.CopyTargetsFrom(from);
        if (added.Count > 0) CommitKeepingSelection(rule, added[0]);
    }

    void RefreshHandlers()
    {
        var offered = new List<FileTarget>();
        if (SelectedRule is { } rule)
        {
            if (!_fileHandlers.TryGetValue(rule.Extension, out var handlers))
                _fileHandlers[rule.Extension] = handlers = FileHandlers.Discover(rule.Extension, _pickerExe);
            offered = handlers
                .Where(h => !rule.Targets.Any(t =>
                    string.Equals(t.Exe, h.Exe, StringComparison.OrdinalIgnoreCase) && t.Args.SequenceEqual(h.Args)))
                .ToList();
        }
        var any = offered.Count > 0;
        HandlerCombo.ItemsSource = any ? offered : new List<FileTarget> { new() { Label = "No other apps found for this file type" } };
        HandlerCombo.SelectedIndex = 0;
        HandlerCombo.IsEnabled = any;
        AddHandlerButton.IsEnabled = any;
    }

    void AddHandler_Click(object s, RoutedEventArgs e)
    {
        if (HandlerCombo.SelectedItem is FileTarget t)
            AddTarget(new FileTarget { Label = t.Label, Exe = t.Exe, Args = t.Args.ToList() });
    }

    void ExtensionList_SelectionChanged(object s, SelectionChangedEventArgs e) => RefreshTargets(null);

    void AddExtension_Click(object s, RoutedEventArgs e)
    {
        var ext = AppConfig.NormalizeExtension(ExtensionBox.Text);
        if (ext == null) return;
        var rule = _config.FindExtension(ext);
        if (rule == null)
        {
            SnapshotDefaults(new[] { ext });
            rule = new ExtensionRule { Extension = ext };
            _config.Extensions.Add(rule);
            Commit();
        }
        ExtensionBox.Clear();
        RefreshExtensions(rule);
    }

    void RemoveExtension_Click(object s, RoutedEventArgs e)
    {
        if (SelectedRule is not { } rule) return;
        _config.Extensions.Remove(rule);
        Commit();
        RefreshExtensions(null);
    }

    void AddTarget(FileTarget target)
    {
        if (SelectedRule is not { } rule) return;
        if (rule.Targets.Any(t => t.Label == target.Label)) return;
        rule.Targets.Add(target);
        CommitKeepingSelection(rule, target);
    }

    void CommitKeepingSelection(ExtensionRule rule, FileTarget? target)
    {
        Commit();
        RefreshExtensions(rule);
        RefreshTargets(target);
    }

    void AddCatalog_Click(object s, RoutedEventArgs e)
    {
        if (CatalogCombo.SelectedItem is FileTarget t)
            AddTarget(new FileTarget { Label = t.Label, Exe = t.Exe, Args = t.Args.ToList(), AppId = t.AppId });
    }

    void BrowseExe_Click(object s, RoutedEventArgs e) => BrowseProgram(this, CustomExe, CustomLabel);

    internal static void BrowseProgram(Window owner, TextBox exe, TextBox label)
    {
        var dialog = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe" };
        if (dialog.ShowDialog(owner) != true) return;
        exe.Text = dialog.FileName;
        if (string.IsNullOrWhiteSpace(label.Text))
            label.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
    }

    void AddCustom_Click(object s, RoutedEventArgs e)
    {
        var exe = CustomExe.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(CustomLabel.Text) || !File.Exists(exe)) return;
        if (!Launcher.CanLaunch(exe))
        {
            MessageBox.Show(this, ProgramNotAllowed, "App Dispatcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        AddTarget(new FileTarget { Label = CustomLabel.Text.Trim(), Exe = exe, Args = TargetResolver.ParseArgs(CustomArgs.Text) });
        CustomLabel.Clear();
        CustomExe.Clear();
        CustomArgs.Text = "{file}";
    }

    void Up_Click(object s, RoutedEventArgs e) => MoveTarget(-1);

    void Down_Click(object s, RoutedEventArgs e) => MoveTarget(1);

    void MoveTarget(int delta)
    {
        if (SelectedRule is not { } rule || TargetList.SelectedItem is not FileTarget t) return;
        var to = rule.Targets.IndexOf(t) + delta;
        if (to < 0 || to >= rule.Targets.Count) return;
        rule.Targets.Remove(t);
        rule.Targets.Insert(to, t);
        CommitKeepingSelection(rule, t);
    }

    void RemoveTarget_Click(object s, RoutedEventArgs e)
    {
        if (SelectedRule is not { } rule || TargetList.SelectedItem is not FileTarget t) return;
        rule.Targets.Remove(t);
        CommitKeepingSelection(rule, null);
    }

    // ---- Links ----

    void RefreshRules()
    {
        RulesGrid.ItemsSource = null;
        RulesGrid.ItemsSource = _config.Rules;
    }

    void RefreshBrowsers()
    {
        var selected = (BrowserCombo.SelectedItem as BrowserTarget)?.Display;
        var browsers = BrowserDiscovery.Discover(_config.CustomBrowsers, _pickerExe, _config.BrowserOrder);
        var showPicker = new BrowserTarget { Browser = Rule.ShowPicker };
        var options = browsers.Prepend(showPicker).ToList();
        BrowserCombo.ItemsSource = options;
        // With a default browser set, a new rule is most likely an exception that should ask.
        BrowserCombo.SelectedItem = options.FirstOrDefault(b => b.Display == selected)
            ?? (_config.DefaultBrowser == null ? browsers.FirstOrDefault() ?? showPicker : showPicker);

        _loadingDefaultLink = true;
        DefaultLinkCombo.ItemsSource = options;
        DefaultLinkCombo.SelectedItem = _config.DefaultBrowser == null
            ? showPicker
            : browsers.FirstOrDefault(b => b.Matches(_config.DefaultBrowser, _config.DefaultProfileId ?? "")) ?? showPicker;
        _loadingDefaultLink = false;
        RefreshLinkGuide();

        RefreshBrowserList(browsers, (BrowserList.SelectedItem as BrowserRow)?.Display);

        // Removing a browser offers it again, because this filters the list found at startup.
        var offered = _detectedBrowsers
            .Where(d => !_config.CustomBrowsers.Any(c =>
                string.Equals(c.Exe, d.Exe, StringComparison.OrdinalIgnoreCase) && c.Args.SequenceEqual(d.Args)))
            .ToList();
        var any = offered.Count > 0;
        DetectedCombo.ItemsSource = any ? offered : new List<CustomBrowser> { new() { Label = "No other browsers found" } };
        DetectedCombo.SelectedIndex = 0;
        DetectedCombo.IsEnabled = any;
        AddDetectedButton.IsEnabled = any;
    }

    void DefaultLink_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_loadingDefaultLink || DefaultLinkCombo.SelectedItem is not BrowserTarget t) return;
        var asks = t.Browser == Rule.ShowPicker;
        _config.DefaultBrowser = asks ? null : t.Browser;
        _config.DefaultProfileId = asks ? null : t.ProfileId;
        Commit();
    }

    /// <summary>
    /// Hands the link to Windows rather than to the picker, to test the whole path from Windows' default.
    /// Only web links: the shell would also run a program or open a file given here.
    /// </summary>
    void TryLink_Click(object s, RoutedEventArgs e)
    {
        if (Launcher.WebLink(TryLinkBox.Text) is not { } url)
        {
            MessageBox.Show(this, "Enter a web link, such as https://example.com/.", "App Dispatcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
    }

    void AddDetected_Click(object s, RoutedEventArgs e)
    {
        if (DetectedCombo.SelectedItem is CustomBrowser b) TryAddBrowser(b, this);
    }

    void AddCustomBrowser_Click(object s, RoutedEventArgs e) =>
        new CustomBrowserWindow(TryAddBrowser) { Owner = this }.ShowDialog();

    /// <param name="owner">Where to show a problem, so it appears over the dialog that caused it.</param>
    bool TryAddBrowser(CustomBrowser browser, Window owner)
    {
        var problem =
            browser.Label.Length == 0 ? "Enter a label." :
            string.Equals(browser.Label, Rule.ShowPicker, StringComparison.OrdinalIgnoreCase) ? "That label is reserved. Choose another." :
            !File.Exists(browser.Exe) ? "Choose a program that exists." :
            !Launcher.CanLaunch(browser.Exe) ? ProgramNotAllowed :
            string.Equals(browser.Exe, _pickerExe, StringComparison.OrdinalIgnoreCase) ? "App Dispatcher can't be one of its own browsers." :
            _config.CustomBrowsers.Any(b => string.Equals(b.Label, browser.Label, StringComparison.OrdinalIgnoreCase)) ? $"There is already a browser called {browser.Label}." :
            null;
        if (problem != null)
        {
            MessageBox.Show(owner, problem, "App Dispatcher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        _config.CustomBrowsers.Add(browser);
        Commit();
        RefreshBrowsers();
        return true;
    }

    void RefreshBrowserList(List<BrowserTarget> browsers, string? select)
    {
        CustomBrowser? AddedAs(BrowserTarget t) =>
            t.CustomArgs == null ? null : _config.CustomBrowsers.FirstOrDefault(c => c.Label == t.Browser);
        var rows = browsers.Select(t => new BrowserRow(t.Display, t, AddedAs(t))).ToList();
        // Still listed, so that one whose program has gone can be removed.
        rows.AddRange(_config.CustomBrowsers
            .Where(c => !rows.Any(r => r.Custom == c))
            .Select(c => new BrowserRow($"{c.Label} (program not found)", null, c)));
        BrowserList.ItemsSource = rows;
        BrowserList.SelectedItem = rows.FirstOrDefault(r => r.Display == select);
        RefreshBrowserButtons();
    }

    void BrowserList_SelectionChanged(object s, SelectionChangedEventArgs e) => RefreshBrowserButtons();

    void RefreshBrowserButtons() => RemoveBrowserButton.IsEnabled = (BrowserList.SelectedItem as BrowserRow)?.Custom != null;

    void BrowserUp_Click(object s, RoutedEventArgs e) => MoveBrowser(-1);

    void BrowserDown_Click(object s, RoutedEventArgs e) => MoveBrowser(1);

    /// <summary>Saves the whole order, so that browsers found later go after the ones arranged here.</summary>
    void MoveBrowser(int delta)
    {
        if (BrowserList.SelectedItem is not BrowserRow { Target: { } moving } ||
            BrowserList.ItemsSource is not List<BrowserRow> rows) return;
        var order = rows.Where(r => r.Target != null).Select(r => r.Target!.OrderKey).ToList();
        var from = order.IndexOf(moving.OrderKey);
        var to = from + delta;
        if (to < 0 || to >= order.Count) return;
        (order[from], order[to]) = (order[to], order[from]);
        _config.BrowserOrder = order;
        Commit();
        RefreshBrowsers(); // Keeps the moved row selected.
    }

    void RemoveBrowser_Click(object s, RoutedEventArgs e)
    {
        if ((BrowserList.SelectedItem as BrowserRow)?.Custom is not { } b) return;
        _config.CustomBrowsers.Remove(b);
        _config.BrowserOrder.Remove(new BrowserTarget { Browser = b.Label }.OrderKey);
        // A rule for a browser that's gone could never fire again.
        _config.Rules.RemoveAll(r => r.Browser == b.Label && r.ProfileId.Length == 0);
        if (_config.DefaultBrowser == b.Label && string.IsNullOrEmpty(_config.DefaultProfileId))
        {
            _config.DefaultBrowser = null;
            _config.DefaultProfileId = null;
        }
        Commit();
        RefreshBrowsers();
        RefreshRules();
    }

    void AddRule_Click(object s, RoutedEventArgs e)
    {
        if (BrowserCombo.SelectedItem is not BrowserTarget t || string.IsNullOrWhiteSpace(DomainBox.Text)) return;
        _config.SetRule(DomainBox.Text, t.Browser, t.ProfileId, t.ProfileName);
        Commit();
        DomainBox.Clear();
        RefreshRules();
    }

    // Selecting a rule loads it into the edit fields; "Update selected" replaces it.
    void RulesGrid_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not Rule r) return;
        DomainBox.Text = r.Domain;
        BrowserCombo.SelectedItem = (BrowserCombo.ItemsSource as List<BrowserTarget>)?
            .FirstOrDefault(t => t.Matches(r.Browser, r.ProfileId));
    }

    void UpdateRule_Click(object s, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not Rule old ||
            BrowserCombo.SelectedItem is not BrowserTarget t ||
            string.IsNullOrWhiteSpace(DomainBox.Text)) return;
        _config.Rules.Remove(old);
        _config.SetRule(DomainBox.Text, t.Browser, t.ProfileId, t.ProfileName);
        Commit();
        RefreshRules();
    }

    void RemoveRule_Click(object s, RoutedEventArgs e)
    {
        if (RulesGrid.SelectedItem is not Rule r) return;
        _config.Rules.Remove(r);
        Commit();
        RefreshRules();
    }
}
