using SipPhone.Core;

namespace SipPhone;

internal sealed partial class MainForm
{
    // Tests page
    private readonly TextBox _testTarget = new() { PlaceholderText = "leer = Server", Width = 220 };
    private readonly ListView _results = NewList(("Zeit", 70), ("Test", 100), ("Status", 70), ("Ergebnis", 520));
    private readonly TextBox _resultDetails = NewMonoBox();
    private readonly ListView _findings = NewList(("Bewertung", 80), ("Befund", 300), ("Hinweis", 640));
    private readonly List<Button> _testButtons = new();

    // Call page
    private TabPage _callPage = null!;
    private readonly TextBox _callTarget = new() { Width = 260, PlaceholderText = "100, 10.0.0.5 oder sip:bob@host" };
    private readonly Button _dial = new() { Text = "Anrufen", AutoSize = true };
    private readonly Button _answer = new() { Text = "Annehmen", AutoSize = true };
    private readonly Button _reject = new() { Text = "Ablehnen", AutoSize = true };
    private readonly Button _hangup = new() { Text = "Auflegen", AutoSize = true };
    private readonly Button _hold = new() { Text = "Halten", AutoSize = true };
    private readonly CheckBox _mute = new() { Text = "Stumm", Appearance = Appearance.Button, AutoSize = true, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Label _callStatus = new() { Text = "Bereit", AutoSize = true, Font = new Font("Segoe UI", 12f, FontStyle.Bold), Padding = new Padding(0, 6, 0, 6) };
    private readonly ListView _liveStats = NewList(("Messwert", 190), ("Wert", 330));
    private readonly TextBox _callLog = NewMonoBox();
    private readonly List<Button> _dtmfButtons = new();

    // Trace page
    private readonly ListView _trace = NewList(("#", 45), ("Zeit", 95), ("", 28), ("Gegenstelle", 150), ("Nachricht", 260), ("CSeq", 110), ("Call-ID", 260));
    private readonly TextBox _traceRaw = NewMonoBox();
    private readonly ComboBox _traceFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly CheckBox _autoScroll = new() { Text = "Automatisch scrollen", Checked = true, AutoSize = true, Margin = new Padding(12, 6, 3, 3) };

    // Flow page
    private readonly ComboBox _flowDialog = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 560 };
    private readonly TextBox _flowText = NewMonoBox();

    // ─── Tests

    private TabPage BuildTestsPage()
    {
        var page = new TabPage("Tests") { Padding = new Padding(6) };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        bar.Controls.Add(new Label { Text = "Ziel:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        bar.Controls.Add(_testTarget);
        AddTestButton(bar, "Alle Tests", RunAllTestsAsync);
        AddTestButton(bar, "DNS prüfen", () => _engine.ResolveAsync(_testTarget.Text));
        AddTestButton(bar, "OPTIONS-Ping", () => _engine.OptionsPingAsync(_testTarget.Text));
        AddTestButton(bar, "Registrieren", () => _engine.RegisterAsync());
        AddTestButton(bar, "Abmelden", () => _engine.UnregisterAsync());

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        var top = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 700 };
        top.Panel1.Controls.Add(_results);
        top.Panel2.Controls.Add(_resultDetails);
        split.Panel1.Controls.Add(top);
        split.Panel2.Controls.Add(_findings);
        split.Panel2.Controls.Add(new Label { Text = "Auswertung", Dock = DockStyle.Top, Font = new Font(Font, FontStyle.Bold), Height = 22 });

        _results.SelectedIndexChanged += (_, _) =>
        {
            if (_results.SelectedItems.Count == 0 || _results.SelectedItems[0].Tag is not TestResult r) return;
            _resultDetails.Text = $"{r.Name}: {r.Summary}\r\n\r\n" + string.Join("\r\n", r.Details);
        };
        _findings.ShowItemToolTips = true;

        page.Controls.Add(split);
        page.Controls.Add(bar);
        RefreshFindings();
        return page;
    }

    private void AddTestButton(FlowLayoutPanel bar, string text, Func<Task> run)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += async (_, _) =>
        {
            if (!EnsureStack()) return;
            SetTestButtons(false);
            try { await run(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { SetTestButtons(true); RefreshFindings(); }
        };
        _testButtons.Add(button);
        bar.Controls.Add(button);
    }

    private void SetTestButtons(bool enabled)
    {
        foreach (var b in _testButtons) b.Enabled = enabled;
        UseWaitCursor = !enabled;
    }

    private async Task RunAllTestsAsync()
    {
        var target = _testTarget.Text.Trim();
        if (target.Length == 0 && !_engine.Settings.HasServer)
        {
            MessageBox.Show(this, "Im Peer-to-Peer-Modus bitte ein Ziel eintragen (z. B. die IP des anderen Telefons).",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var dns = await _engine.ResolveAsync(target);
        if (dns.Outcome == Outcome.Failed) return;
        await _engine.OptionsPingAsync(target);
        if (_engine.Settings.HasServer && _engine.Settings.Username.Length > 0 && target.Length == 0)
            await _engine.RegisterAsync();
    }

    private void AddResult(TestResult r)
    {
        var item = new ListViewItem([r.Time.ToString("HH:mm:ss"), r.Name, OutcomeText(r.Outcome), r.Summary])
        {
            Tag = r, ForeColor = OutcomeColor(r.Outcome), UseItemStyleForSubItems = true,
        };
        _results.Items.Add(item);
        item.EnsureVisible();
        item.Selected = true;
    }

    private void RefreshFindings()
    {
        var findings = Analyzer.Analyze(_engine.Results, _calls.History, _engine.Tracer.Snapshot());
        _findings.BeginUpdate();
        _findings.Items.Clear();
        foreach (var f in findings)
            _findings.Items.Add(new ListViewItem([OutcomeText(f.Severity), f.Title, f.Hint])
                { ForeColor = OutcomeColor(f.Severity), ToolTipText = f.Hint });
        if (findings.Count == 0)
            _findings.Items.Add(new ListViewItem(["", "Noch keine Tests", "Oben „Alle Tests“ klicken oder einen Testanruf machen."]));
        _findings.EndUpdate();
    }

    // ─── Call

    private TabPage BuildCallPage()
    {
        _callPage = new TabPage("Anruf") { Padding = new Padding(6) };

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        bar.Controls.Add(new Label { Text = "Ziel:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        bar.Controls.AddRange([_callTarget, _dial, _answer, _reject, _hangup, _hold, _mute]);

        var keypad = new TableLayoutPanel { ColumnCount = 3, RowCount = 4, Width = 186, Height = 196, Margin = new Padding(3, 3, 12, 3) };
        foreach (var key in "123456789*0#")
        {
            var b = new Button { Text = key.ToString(), Width = 56, Height = 42, Font = new Font("Segoe UI", 12f) };
            b.Click += async (_, _) => await Safe(() => _calls.SendDtmfAsync(key));
            _dtmfButtons.Add(b);
            keypad.Controls.Add(b);
        }
        var keypadBox = new GroupBox { Text = "DTMF", Dock = DockStyle.Left, Width = 206 };
        keypadBox.Controls.Add(keypad);
        keypad.Location = new Point(8, 20);

        var statsBox = new GroupBox { Text = "Live-Statistik", Dock = DockStyle.Fill };
        statsBox.Controls.Add(_liveStats);
        var logBox = new GroupBox { Text = "Ablauf", Dock = DockStyle.Fill };
        logBox.Controls.Add(_callLog);

        var middle = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 560 };
        middle.Panel1.Controls.Add(statsBox);
        middle.Panel2.Controls.Add(logBox);

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(middle);
        body.Controls.Add(keypadBox);

        _callPage.Controls.Add(body);
        _callPage.Controls.Add(_callStatus);
        _callStatus.Dock = DockStyle.Top;
        _callPage.Controls.Add(bar);

        _callTarget.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _dial.PerformClick(); } };
        _dial.Click += async (_, _) =>
        {
            if (!EnsureStack() || _callTarget.Text.Trim().Length == 0) return;
            _callLog.Clear();
            SaveSettings();
            await Safe(() => _calls.CallAsync(_callTarget.Text));
        };
        _answer.Click += async (_, _) => await Safe(_calls.AnswerAsync);
        _reject.Click += (_, _) => _calls.Reject();
        _hangup.Click += (_, _) => _calls.Hangup();
        _hold.Click += async (_, _) => await Safe(_calls.ToggleHoldAsync);
        _mute.CheckedChanged += async (_, _) => { if (_mute.Checked != _calls.IsMuted) await Safe(() => _calls.SetMutedAsync(_mute.Checked)); };

        OnCallState(CallState.Idle, "Bereit");
        return _callPage;
    }

    private async Task Safe(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void OnCallState(CallState state, string text)
    {
        _callStatus.Text = text;
        _callStatus.ForeColor = state switch
        {
            CallState.Connected => Color.FromArgb(26, 127, 55),
            CallState.Incoming => Color.FromArgb(9, 105, 218),
            CallState.OnHold => Color.FromArgb(154, 103, 0),
            _ => SystemColors.ControlText,
        };
        bool inCall = state is CallState.Connected or CallState.OnHold;
        _dial.Enabled = state == CallState.Idle;
        _answer.Enabled = _reject.Enabled = state == CallState.Incoming;
        _hangup.Enabled = state is not CallState.Idle;
        _hold.Enabled = inCall;
        _hold.Text = state == CallState.OnHold ? "Fortsetzen" : "Halten";
        _mute.Enabled = inCall;
        if (state == CallState.Idle) _mute.Checked = false;
        foreach (var b in _dtmfButtons) b.Enabled = state == CallState.Connected;
        _callPage.Text = state == CallState.Incoming ? "Anruf ●" : "Anruf";
        if (text.Length > 0) AppendCallLog(text);
        if (state == CallState.Idle) RefreshLiveStats();
    }

    private void AppendCallLog(string text) =>
        _callLog.AppendText($"{DateTime.Now:HH:mm:ss.fff}  {text}\r\n");

    private void RefreshLiveStats()
    {
        RtpStats m;
        CallRecord? record = _calls.Current;
        if (record is not null) m = _calls.LiveStats;
        else if (_calls.History.LastOrDefault() is { } last) { record = last; m = last.Media; }
        else return;

        var rows = new List<(string, string)>
        {
            ("Gegenstelle", record.Remote),
            ("Zustand", _calls.Current is null ? "beendet: " + record.Result : _callStatus.Text),
            ("Dauer", _calls.Current is null ? (record.Duration?.ToString(@"mm\:ss") ?? "–") : _calls.Elapsed.ToString(@"mm\:ss")),
            ("Klingeln nach", record.RingingAfter is { } r ? $"{r.TotalMilliseconds:0} ms" : "–"),
            ("Verbunden nach", record.AnsweredAfter is { } a ? $"{a.TotalSeconds:0.0} s" : "–"),
            ("Codec", m.Codec.Length > 0 ? m.Codec : "–"),
            ("RTP empfangen", $"{m.PacketsReceived} Pakete ({m.BytesReceived / 1024.0:0.0} KB)"),
            ("RTP gesendet", $"{m.PacketsSent} Pakete"),
            ("Paketverlust", $"{m.PacketsLost} von {m.PacketsExpected} ({m.LossPercent:0.00} %)"),
            ("Jitter", $"{m.JitterMs:0.0} ms (max {m.MaxJitterMs:0.0} ms)"),
            ("Außer der Reihe", m.OutOfOrder.ToString()),
            ("RTP-Ziel laut SDP", m.RtpTarget.Length > 0 ? m.RtpTarget : "–"),
            ("RTP kommt von", m.RtpSource.Length > 0 ? m.RtpSource + (m.SourceDiffersFromSdp ? "  ⚠ NAT" : "") : "–"),
            ("Letztes Paket vor", m.SecondsSinceLastPacket is { } s ? $"{s:0.0} s" : "–"),
            ("Gegenstelle: Verlust", m.RemoteLossPercent is { } rl ? $"{rl:0.0} % (gesamt {m.RemoteLostTotal})" : "noch kein RTCP-Bericht"),
            ("Gegenstelle: Jitter", m.RemoteJitterMs is { } rj ? $"{rj:0.0} ms" : "–"),
        };

        _liveStats.BeginUpdate();
        if (_liveStats.Items.Count != rows.Count)
        {
            _liveStats.Items.Clear();
            foreach (var (k, _) in rows) _liveStats.Items.Add(new ListViewItem([k, ""]));
        }
        for (int i = 0; i < rows.Count; i++) _liveStats.Items[i].SubItems[1].Text = rows[i].Item2;
        _liveStats.EndUpdate();
    }

    // ─── SIP trace

    private TabPage BuildTracePage()
    {
        var page = new TabPage("SIP-Trace") { Padding = new Padding(6) };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var clear = new Button { Text = "Leeren", AutoSize = true };
        var copy = new Button { Text = "Nachricht kopieren", AutoSize = true };
        bar.Controls.Add(new Label { Text = "Dialog:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        bar.Controls.AddRange([_traceFilter, clear, copy, _autoScroll]);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 330 };
        split.Panel1.Controls.Add(_trace);
        split.Panel2.Controls.Add(_traceRaw);
        page.Controls.Add(split);
        page.Controls.Add(bar);

        _traceFilter.Items.Add("Alle Nachrichten");
        _traceFilter.SelectedIndex = 0;
        _traceFilter.SelectedIndexChanged += (_, _) => RebuildTraceList();
        clear.Click += (_, _) => _engine.Tracer.Clear();
        copy.Click += (_, _) => { if (_traceRaw.TextLength > 0) Clipboard.SetText(_traceRaw.Text); };
        _trace.SelectedIndexChanged += (_, _) =>
        {
            if (_trace.SelectedItems.Count > 0 && _trace.SelectedItems[0].Tag is TraceEntry e)
                _traceRaw.Text = e.Raw.Replace("\r\n", "\n").Replace("\n", "\r\n");
        };
        return page;
    }

    private string? SelectedCallId(ComboBox box) =>
        box.SelectedItem is DialogItem d ? d.CallId : null;

    private void AddTrace(TraceEntry e)
    {
        // Keep the dialog pickers up to date.
        if (e.CallId.Length > 0 && !_traceFilter.Items.OfType<DialogItem>().Any(d => d.CallId == e.CallId))
        {
            var item = new DialogItem(e.CallId, $"{e.Time:HH:mm:ss}  {e.CSeqMethod,-9} {e.Remote}  ({Short(e.CallId)})");
            _traceFilter.Items.Add(item);
            _flowDialog.Items.Add(item);
            if (_flowDialog.SelectedIndex < 0 || e.CSeqMethod == "INVITE") _flowDialog.SelectedItem = item;
        }
        var filter = SelectedCallId(_traceFilter);
        if (filter is null || filter == e.CallId) AddTraceRow(e);
        if (SelectedCallId(_flowDialog) == e.CallId) RenderFlow();
    }

    private void AddTraceRow(TraceEntry e)
    {
        var arrow = e.Direction == TraceDirection.Out ? "→" : "←";
        var label = e.Label + (e.HasSdp ? $"  [SDP: {e.SdpCodecs}]" : "") + (e.IsRetransmit ? "  (Wiederholung)" : "");
        var item = new ListViewItem([e.Index.ToString(), e.Time.ToString("HH:mm:ss.fff"), arrow, e.Remote, label, $"{e.CSeq} {e.CSeqMethod}", e.CallId])
        {
            Tag = e,
            ForeColor = e.StatusCode >= 400 || e.StatusCode == -1 ? Color.FromArgb(207, 34, 46)
                      : e.IsRetransmit ? Color.FromArgb(154, 103, 0)
                      : e.Direction == TraceDirection.Out ? Color.FromArgb(9, 105, 218)
                      : SystemColors.ControlText,
        };
        _trace.Items.Add(item);
        if (_autoScroll.Checked) item.EnsureVisible();
    }

    private void RebuildTraceList()
    {
        var filter = SelectedCallId(_traceFilter);
        _trace.BeginUpdate();
        _trace.Items.Clear();
        foreach (var e in _engine.Tracer.Snapshot().Where(e => filter is null || e.CallId == filter)) AddTraceRow(e);
        _trace.EndUpdate();
        _traceRaw.Clear();
    }

    private void ClearTraceUi()
    {
        _trace.Items.Clear();
        _traceRaw.Clear();
        while (_traceFilter.Items.Count > 1) _traceFilter.Items.RemoveAt(1);
        _traceFilter.SelectedIndex = 0;
        _flowDialog.Items.Clear();
        _flowText.Clear();
    }

    // ─── Call flow

    private TabPage BuildFlowPage()
    {
        var page = new TabPage("Call-Flow") { Padding = new Padding(6) };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var all = new Button { Text = "Alle Dialoge zusammen", AutoSize = true };
        var copy = new Button { Text = "Kopieren", AutoSize = true };
        bar.Controls.Add(new Label { Text = "Dialog:", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        bar.Controls.AddRange([_flowDialog, all, copy]);
        page.Controls.Add(_flowText);
        page.Controls.Add(bar);

        _flowDialog.SelectedIndexChanged += (_, _) => RenderFlow();
        all.Click += (_, _) => _flowText.Text = Crlf(CallFlowRenderer.Render(_engine.Tracer.Snapshot()));
        copy.Click += (_, _) => { if (_flowText.TextLength > 0) Clipboard.SetText(_flowText.Text); };
        return page;
    }

    private void RenderFlow()
    {
        var id = SelectedCallId(_flowDialog);
        if (id is null) return;
        _flowText.Text = Crlf(CallFlowRenderer.Render(_engine.Tracer.Snapshot().Where(e => e.CallId == id)));
    }

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static string Short(string callId) => callId.Length > 10 ? callId[..10] + "…" : callId;

    private sealed record DialogItem(string CallId, string Text)
    {
        public override string ToString() => Text;
    }
}
