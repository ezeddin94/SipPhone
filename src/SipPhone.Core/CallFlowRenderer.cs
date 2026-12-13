using System.Text;

namespace SipPhone.Core;

/// <summary>
/// Draws a text ladder diagram of SIP messages, one column per endpoint:
/// <code>
///                     Lokal                 10.0.0.1:5060
/// 12:00:01.120          |──── INVITE (SDP) ─────►|
/// 12:00:01.180          |◄──── 100 Trying ───────|
/// </code>
/// </summary>
public static class CallFlowRenderer
{
    private const int ColumnWidth = 30;
    private const int TimeWidth = 14;

    public static string Render(IEnumerable<TraceEntry> entries, string localName = "Lokal")
    {
        var list = entries.ToList();
        if (list.Count == 0) return "(keine SIP-Nachrichten)";

        var remotes = list.Select(e => e.Remote).Distinct().ToList();
        var columns = new List<string> { localName };
        columns.AddRange(remotes);
        int width = columns.Count * ColumnWidth;

        var sb = new StringBuilder();
        sb.Append(' ', TimeWidth);
        foreach (var c in columns) sb.Append(Center(c, ColumnWidth));
        sb.AppendLine();
        sb.Append(' ', TimeWidth);
        sb.AppendLine(Lifelines(columns.Count, width));

        foreach (var e in list)
        {
            int remoteCol = remotes.IndexOf(e.Remote) + 1;
            var label = e.Label + (e.HasSdp ? " (SDP)" : "") + (e.IsRetransmit ? " [wdh.]" : "");
            sb.Append(e.Time.ToString("HH:mm:ss.fff").PadRight(TimeWidth));
            sb.AppendLine(Arrow(columns.Count, width, 0, remoteCol, e.Direction == TraceDirection.Out, label));
        }
        return sb.ToString();
    }

    private static int X(int column) => column * ColumnWidth + ColumnWidth / 2;

    private static string Lifelines(int count, int width)
    {
        var line = new char[width];
        Array.Fill(line, ' ');
        for (int i = 0; i < count; i++) line[X(i)] = '|';
        return new string(line).TrimEnd();
    }

    private static string Arrow(int count, int width, int local, int remote, bool outgoing, string label)
    {
        var line = Lifelines(count, width).PadRight(width).ToCharArray();
        int from = X(local), to = X(remote);
        for (int x = from + 1; x < to; x++) line[x] = '─';
        if (outgoing) line[to - 1] = '►';
        else line[from + 1] = '◄';

        // Put the label in the middle of the arrow, leaving one dash on each side.
        int space = to - from - 5;
        if (label.Length > space) label = label[..Math.Max(0, space - 1)] + "…";
        var text = " " + label + " ";
        int start = from + 1 + (to - from - 1 - text.Length) / 2;
        for (int i = 0; i < text.Length; i++) line[start + i] = text[i];
        return new string(line).TrimEnd();
    }

    private static string Center(string text, int width)
    {
        if (text.Length >= width - 1) text = text[..(width - 2)] + "…";
        int left = (width - text.Length) / 2;
        return (new string(' ', left) + text).PadRight(width);
    }
}
