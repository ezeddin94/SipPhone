using System.Diagnostics;
using System.Net.Sockets;
using SipPhone.Core;

namespace SipPhone;

/// <summary>Main window: account settings on top, four tabs for tests, call, SIP trace and call flow.</summary>
internal sealed partial class MainForm : Form
{
    private readonly SipEngine _engine = new();
    private readonly WindowsAudio _audio = new();
    private readonly CallManager _calls;
    private readonly SettingsStore.Stored _stored = SettingsStore.Load();
    private readonly System.Windows.Forms.Timer _statsTimer = new() { Interval = 1000 };

    // Account
    private readonly TextBox _server = new() { PlaceholderText = "leer = Peer-to-Peer" };
    private readonly TextBox _user = new();
    private readonly TextBox _authUser = new() { PlaceholderText = "optional" };
    private readonly TextBox _password = new() { UseSystemPasswordChar = true };
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Value = 5070 };
    private readonly ComboBox _transport = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _mic = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _speaker = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button _apply = new() { Text = "Übernehmen && starten", AutoSize = true };

    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly ToolStripStatusLabel _stackStatus = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _regStatus = new() { Text = "Nicht registriert" };

    public MainForm()
    {
        _calls = new CallManager(_engine, _audio);
        Text = "SipPhone – SIP Diagnose-Tool";
        Width = 1180;
        Height = 820;
        MinimumSize = new Size(980, 640);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        Controls.Add(_tabs);
        Controls.Add(BuildAccountBox());
        Controls.Add(BuildMenu());
        Controls.Add(BuildStatusBar());

        _tabs.TabPages.Add(BuildTestsPage());
        _tabs.TabPages.Add(BuildCallPage());
        _tabs.TabPages.Add(BuildTracePage());
        _tabs.TabPages.Add(BuildFlowPage());

        WireEngine();
        LoadSettingsIntoUi();
        _statsTimer.Tick += (_, _) => RefreshLiveStats();
        _statsTimer.Start();
        Shown += (_, _) => StartStack(showErrors: false);
        FormClosing += OnClosing;
    }

    // ─── Layout

    private MenuStrip BuildMenu()
    {
        var file = new ToolStripMenuItem("&Datei");
        file.DropDownItems.Add(new ToolStripMenuItem("Bericht &speichern …", null, (_, _) => SaveReport(), Keys.Control | Keys.S));
        file.DropDownItems.Add("Bericht in &Zwischenablage (Text)", null, (_, _) => CopyReport());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("Alles &zurücksetzen", null, (_, _) => ResetAll());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("&Beenden", null, (_, _) => Close());

        var help = new ToolStripMenuItem("&Hilfe");
        help.DropDownItems.Add("&Über SipPhone", null, (_, _) => MessageBox.Show(this,
            "SipPhone – SIP Diagnose-Tool\n\nSIP-Trace, Call-Flow, Registrierungs- und OPTIONS-Test,\n" +
            "Testanruf mit RTP-Statistik und Bericht.\n\nGebaut mit .NET 10, Windows Forms und SIPSorcery.",
            "Über SipPhone", MessageBoxButtons.OK, MessageBoxIcon.Information));

        var menu = new MenuStrip { Dock = DockStyle.Top };
        menu.Items.AddRange([file, help]);
        MainMenuStrip = menu;
        return menu;
    }

    private StatusStrip BuildStatusBar()
    {
        var bar = new StatusStrip();
        bar.Items.AddRange([_stackStatus, _regStatus]);
        return bar;
    }

    private GroupBox BuildAccountBox()
    {
        var box = new GroupBox { Text = "Konto und Netzwerk", Dock = DockStyle.Top, Height = 132, Padding = new Padding(8, 4, 8, 4) };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 3 };
        for (int i = 0; i < 3; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        }

        _transport.Items.AddRange(["UDP", "TCP"]);
        AddRow(grid, 0, ("Server", _server), ("Benutzer", _user), ("Passwort", _password));
        AddRow(grid, 1, ("Auth-Benutzer", _authUser), ("Lokaler Port", _port), ("Transport", _transport));
        AddRow(grid, 2, ("Mikrofon", _mic), ("Lautsprecher", _speaker), ("", _apply));
        _apply.Dock = DockStyle.None;
        _apply.Anchor = AnchorStyles.Left;
        _apply.Click += (_, _) => StartStack(showErrors: true);
        box.Controls.Add(grid);
        return box;
    }

    private static void AddRow(TableLayoutPanel grid, int row, params (string Label, Control Control)[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            grid.Controls.Add(new Label { Text = cells[i].Label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) }, i * 2, row);
            cells[i].Control.Dock = DockStyle.Fill;
            cells[i].Control.Margin = new Padding(3, 3, 14, 3);
            grid.Controls.Add(cells[i].Control, i * 2 + 1, row);
        }
    }

    private static ListView NewList(params (string Header, int Width)[] columns)
    {
        var list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false,
            GridLines = false, MultiSelect = false,
        };
        foreach (var (header, width) in columns) list.Columns.Add(header, width);
        return list;
    }

    private static TextBox NewMonoBox() => new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font("Consolas", 9.5f), BackColor = SystemColors.Window,
    };

    // ─── Settings and stack

    private void LoadSettingsIntoUi()
    {
        var s = SettingsStore.ToSettings(_stored);
        _server.Text = s.Server;
        _user.Text = s.Username;
        _authUser.Text = s.AuthUsername;
        _password.Text = s.Password;
        _port.Value = Math.Clamp(s.LocalPort, 1024, 65535);
        _transport.SelectedIndex = s.Transport == SipTransportKind.Tcp ? 1 : 0;
        _callTarget.Text = _stored.LastTarget;

        FillDevices(_mic, SafeDevices(WindowsAudio.InputDevices), _stored.InputDevice);
        FillDevices(_speaker, SafeDevices(WindowsAudio.OutputDevices), _stored.OutputDevice);
    }

    private static IReadOnlyList<string> SafeDevices(Func<IReadOnlyList<string>> list)
    {
        try { return list(); } catch { return []; }
    }

    private static void FillDevices(ComboBox box, IReadOnlyList<string> devices, string selected)
    {
        box.Items.Clear();
        box.Items.Add("Windows-Standard");
        foreach (var d in devices) box.Items.Add(d);
        int idx = box.Items.IndexOf(selected);
        box.SelectedIndex = idx > 0 ? idx : 0;
    }

    private DiagSettings ReadSettingsFromUi() => new()
    {
        Server = _server.Text.Trim(),
        Username = _user.Text.Trim(),
        AuthUsername = _authUser.Text.Trim(),
        Password = _password.Text,
        LocalPort = (int)_port.Value,
        Transport = _transport.SelectedIndex == 1 ? SipTransportKind.Tcp : SipTransportKind.Udp,
    };

    private void SaveSettings()
    {
        var s = ReadSettingsFromUi();
        _stored.Server = s.Server;
        _stored.Username = s.Username;
        _stored.AuthUsername = s.AuthUsername;
        _stored.ProtectedPassword = SettingsStore.Protect(s.Password);
        _stored.LocalPort = s.LocalPort;
        _stored.Transport = s.Transport.ToString();
        _stored.InputDevice = _mic.SelectedIndex > 0 ? _mic.Text : "";
        _stored.OutputDevice = _speaker.SelectedIndex > 0 ? _speaker.Text : "";
        _stored.LastTarget = _callTarget.Text.Trim();
        SettingsStore.Save(_stored);
    }

    private bool StartStack(bool showErrors)
    {
        if (_calls.State != CallState.Idle)
        {
            MessageBox.Show(this, "Bitte erst den laufenden Anruf beenden.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        var settings = ReadSettingsFromUi();
        _audio.InputDevice = _mic.SelectedIndex - 1;       // index 0 = Windows default = -1
        _audio.OutputDevice = _speaker.SelectedIndex - 1;
        try
        {
            _engine.Start(settings);
            _calls.Attach();
            SaveSettings();
            _stackStatus.Text = $"SIP-Stack läuft auf {_engine.LocalEndPoint} · " +
                (settings.HasServer ? $"Server {settings.Server}" : "Peer-to-Peer-Modus");
            return true;
        }
        catch (SocketException ex)
        {
            _stackStatus.Text = $"Port {settings.LocalPort} ist belegt";
            if (showErrors)
                MessageBox.Show(this,
                    $"Port {settings.LocalPort} kann nicht geöffnet werden:\n{ex.Message}\n\n" +
                    "Läuft schon ein Softphone (z. B. PhonerLite auf 5060)? Einen anderen lokalen Port wählen.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        catch (Exception ex)
        {
            _stackStatus.Text = "Fehler beim Start: " + ex.Message;
            if (showErrors) MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private bool EnsureStack()
    {
        if (_engine.IsRunning) return true;
        return StartStack(showErrors: true);
    }

    private void WireEngine()
    {
        _engine.ResultAdded += r => Ui(() => AddResult(r));
        _engine.RegistrationChanged += (state, text) => Ui(() =>
        {
            _regStatus.Text = text;
            _regStatus.ForeColor = state switch
            {
                RegistrationState.Registered => Color.FromArgb(26, 127, 55),
                RegistrationState.Failed => Color.FromArgb(207, 34, 46),
                _ => SystemColors.ControlText,
            };
        });
        _engine.Tracer.EntryAdded += e => Ui(() => AddTrace(e));
        _engine.Tracer.Cleared += () => Ui(ClearTraceUi);

        _calls.StateChanged += (state, text) => Ui(() => OnCallState(state, text));
        _calls.IncomingCall += from => Ui(() =>
        {
            _tabs.SelectedTab = _callPage;
            System.Media.SystemSounds.Asterisk.Play();
            Activate();
        });
        _calls.Log += text => Ui(() => AppendCallLog(text));
        _calls.CallEnded += _ => Ui(RefreshFindings);
    }

    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        _statsTimer.Stop();
        SaveSettings();
        if (_calls.State != CallState.Idle) _calls.Hangup();
        if (_engine.Registration == RegistrationState.Registered)
        {
            e.Cancel = true;                    // unregister first, then close for real
            FormClosing -= OnClosing;
            await _engine.UnregisterAsync();
            _engine.Dispose();
            Close();
            return;
        }
        _engine.Dispose();
    }

    // ─── Report

    private ReportData BuildReport()
    {
        var trace = _engine.Tracer.Snapshot();
        var findings = Analyzer.Analyze(_engine.Results, _calls.History, trace);
        return new ReportData(_engine.Settings, _engine.LocalEndPoint, _engine.Results, _calls.History, trace, findings);
    }

    private void SaveReport()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "HTML-Bericht (*.html)|*.html|Textbericht (*.txt)|*.txt",
            FileName = $"SipPhone-Bericht-{DateTime.Now:yyyyMMdd-HHmm}",
            AddExtension = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var data = BuildReport();
        var html = dlg.FilterIndex == 1;
        File.WriteAllText(dlg.FileName, html ? ReportBuilder.Html(data) : ReportBuilder.Text(data));
        if (MessageBox.Show(this, "Bericht gespeichert. Jetzt öffnen?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
    }

    private void CopyReport()
    {
        Clipboard.SetText(ReportBuilder.Text(BuildReport()));
        _stackStatus.Text = "Textbericht in die Zwischenablage kopiert";
    }

    private void ResetAll()
    {
        if (_calls.State != CallState.Idle) return;
        _engine.ClearResults();
        _engine.Tracer.Clear();
        _results.Items.Clear();
        _resultDetails.Clear();
        _callLog.Clear();
        RefreshFindings();
    }

    // ─── Helpers

    /// <summary>Runs <paramref name="action"/> on the UI thread.</summary>
    private void Ui(Action action)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }

    private static Color OutcomeColor(Outcome o) => o switch
    {
        Outcome.Ok => Color.FromArgb(26, 127, 55),
        Outcome.Warning => Color.FromArgb(154, 103, 0),
        Outcome.Failed => Color.FromArgb(207, 34, 46),
        _ => Color.FromArgb(9, 105, 218),
    };

    private static string OutcomeText(Outcome o) => o switch
    {
        Outcome.Ok => "OK",
        Outcome.Warning => "Warnung",
        Outcome.Failed => "Fehler",
        _ => "Info",
    };
}
