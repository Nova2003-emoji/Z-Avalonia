namespace ZCode.Services;

/// <summary>
/// Minimal Windows/POSIX-style command-line splitter for <c>ZCODE_HOSTD_ARGS</c>.
/// <para>
/// Values such as <c>--workspace=C:\Users\Some Name\workspace</c> must stay a single argument,
/// so a plain <c>Split(' ')</c> is wrong on Windows. This honours single and double quotes and
/// backslash-escaped quotes without interpreting shell metacharacters (argv is passed directly
/// to the process, never through a shell).
/// </para>
/// </summary>
public static class CommandLineSplitter
{
    public static IReadOnlyList<string> Split(string? commandLine)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine)) return result;

        var current = new System.Text.StringBuilder();
        char? quote = null;
        var hasToken = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (quote is not null)
            {
                if (ch == quote)
                {
                    quote = null;
                }
                else if (ch == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == quote)
                {
                    current.Append(quote);
                    i++;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            switch (ch)
            {
                case '"':
                case '\'':
                    quote = ch;
                    hasToken = true;
                    break;
                case ' ':
                case '\t':
                case '\r':
                case '\n':
                    if (hasToken)
                    {
                        result.Add(current.ToString());
                        current.Clear();
                        hasToken = false;
                    }
                    break;
                default:
                    current.Append(ch);
                    hasToken = true;
                    break;
            }
        }

        if (hasToken) result.Add(current.ToString());
        return result;
    }
}
