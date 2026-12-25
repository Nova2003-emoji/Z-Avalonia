using System.Text;

namespace ZCode.ViewModels.Terminal;

/// <summary>
/// Minimal VT cursor tracker used to answer terminal queries that some shells need before they
/// echo input.
/// <para>
/// Windows ConPTY + PowerShell 7 runs PSReadLine, which probes the cursor with DSR
/// (<c>ESC[6n</c>) and waits for a <c>ESC[row;colR</c> response. ConPTY does not synthesize the
/// reply for a nested pwsh process, so the UI layer has to. This class consumes the same byte
/// stream the terminal renders, keeps a 0-based cursor, and returns reply bytes to write back
/// through <c>pty.write</c>.
/// </para>
/// It is deliberately small: enough CSI/OSC handling to keep the cursor honest for prompts,
/// not a full terminal emulator.
/// </summary>
public sealed class VtResponseBridge
{
    private const char Esc = '\u001b';
    private const char Csi = '[';

    private readonly StringBuilder _pending = new();
    private int _row;
    private int _col;
    private int _savedRow;
    private int _savedCol;
    private int _cols;
    private int _rows;

    public VtResponseBridge(int cols = 120, int rows = 32)
    {
        Resize(cols, rows);
    }

    public int Row => _row;

    public int Column => _col;

    /// <summary>Window size in cells; the DSR reply is clamped to it.</summary>
    public void Resize(int cols, int rows)
    {
        _cols = Math.Max(1, cols);
        _rows = Math.Max(1, rows);
        _row = Math.Clamp(_row, 0, _rows - 1);
        _col = Math.Clamp(_col, 0, _cols - 1);
    }

    /// <summary>
    /// Feed one <c>evt.pty.data</c> chunk. Returns the bytes to write back (empty when the chunk
    /// contains no query). Incomplete escape sequences are kept for the next chunk.
    /// </summary>
    public string Feed(string? data)
    {
        if (string.IsNullOrEmpty(data)) return string.Empty;

        var text = _pending.Length == 0 ? data : _pending + data;
        _pending.Clear();
        var replies = new StringBuilder();
        var index = 0;

        while (index < text.Length)
        {
            var current = text[index];
            if (current == Esc)
            {
                if (index + 1 >= text.Length)
                {
                    _pending.Append(text, index, text.Length - index);
                    break;
                }

                var kind = text[index + 1];
                if (kind == Csi)
                {
                    var end = index + 2;
                    while (end < text.Length && !IsCsiFinal(text[end])) end++;
                    if (end >= text.Length)
                    {
                        _pending.Append(text, index, text.Length - index);
                        break;
                    }

                    HandleCsi(text.Substring(index + 2, end - index - 2), text[end], replies);
                    index = end + 1;
                    continue;
                }

                if (kind == ']')
                {
                    // OSC: terminated by BEL or ST (ESC \).
                    var end = index + 2;
                    var terminated = false;
                    while (end < text.Length)
                    {
                        if (text[end] == '\a')
                        {
                            end++;
                            terminated = true;
                            break;
                        }
                        if (text[end] == Esc && end + 1 < text.Length && text[end + 1] == '\\')
                        {
                            end += 2;
                            terminated = true;
                            break;
                        }
                        end++;
                    }
                    if (!terminated)
                    {
                        _pending.Append(text, index, text.Length - index);
                        break;
                    }
                    index = end;
                    continue;
                }

                if (kind == '7')
                {
                    _savedRow = _row;
                    _savedCol = _col;
                    index += 2;
                    continue;
                }

                if (kind == '8')
                {
                    _row = _savedRow;
                    _col = _savedCol;
                    index += 2;
                    continue;
                }

                // Charset designators ESC ( B etc. consume one more byte.
                if (kind is '(' or ')' or '*' or '+' or '#')
                {
                    if (index + 2 >= text.Length)
                    {
                        _pending.Append(text, index, text.Length - index);
                        break;
                    }
                    index += 3;
                    continue;
                }

                index += 2;
                continue;
            }

            switch (current)
            {
                case '\r':
                    _col = 0;
                    break;
                case '\n':
                    AdvanceRow();
                    break;
                case '\b':
                    if (_col > 0) _col--;
                    break;
                case '\t':
                    _col = Math.Min(_cols - 1, (_col / 8 + 1) * 8);
                    break;
                default:
                    if (current >= ' ' && current != '\u007f') AdvanceColumn();
                    break;
            }
            index++;
        }

        return replies.ToString();
    }

    private static bool IsCsiFinal(char value) => value is >= '@' and <= '~';

    private void AdvanceColumn()
    {
        _col++;
        if (_col >= _cols)
        {
            _col = 0;
            AdvanceRow();
        }
    }

    private void AdvanceRow()
    {
        _row = Math.Min(_rows - 1, _row + 1);
    }

    private void HandleCsi(string parameters, char final, StringBuilder replies)
    {
        // Private modes (`?25l`) and intermediates (`!p`) are not cursor movement.
        var cleaned = parameters.TrimStart('?', '>', '<', '=');
        if (cleaned.IndexOf(' ') >= 0 || cleaned.IndexOf('$') >= 0) return;

        var values = ParseParams(cleaned);
        int First(int fallback) => values.Count > 0 && values[0] > 0 ? values[0] : fallback;

        switch (final)
        {
            case 'n':
                if (values.Count > 0 && values[0] == 6)
                {
                    var row = Math.Clamp(_row + 1, 1, _rows);
                    var col = Math.Clamp(_col + 1, 1, _cols);
                    replies.Append(Esc).Append('[').Append(row).Append(';').Append(col).Append('R');
                }
                break;
            case 'H':
            case 'f':
                _row = Math.Clamp(First(1) - 1, 0, _rows - 1);
                _col = Math.Clamp((values.Count > 1 && values[1] > 0 ? values[1] : 1) - 1, 0, _cols - 1);
                break;
            case 'A':
                _row = Math.Max(0, _row - First(1));
                break;
            case 'B':
                _row = Math.Min(_rows - 1, _row + First(1));
                break;
            case 'C':
                _col = Math.Min(_cols - 1, _col + First(1));
                break;
            case 'D':
                _col = Math.Max(0, _col - First(1));
                break;
            case 'E':
                _row = Math.Min(_rows - 1, _row + First(1));
                _col = 0;
                break;
            case 'F':
                _row = Math.Max(0, _row - First(1));
                _col = 0;
                break;
            case 'G':
                _col = Math.Clamp(First(1) - 1, 0, _cols - 1);
                break;
            case 'd':
                _row = Math.Clamp(First(1) - 1, 0, _rows - 1);
                break;
            case 's':
                _savedRow = _row;
                _savedCol = _col;
                break;
            case 'u':
                _row = _savedRow;
                _col = _savedCol;
                break;
        }
    }

    private static List<int> ParseParams(string text)
    {
        var values = new List<int>();
        foreach (var part in text.Split(';'))
        {
            if (part.Length == 0)
            {
                values.Add(0);
                continue;
            }
            values.Add(int.TryParse(part, out var value) ? value : 0);
        }
        return values;
    }
}
