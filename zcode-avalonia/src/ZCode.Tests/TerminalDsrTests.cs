using ZCode.ViewModels.Terminal;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// W3: PSReadLine's DSR (<c>ESC[6n</c>) must be answered with <c>ESC[row;colR</c>, otherwise
/// PowerShell 7 under ConPTY stops echoing typed commands.
/// </summary>
public sealed class TerminalDsrTests
{
    [Fact]
    public void Dsr_at_the_origin_answers_row_one_column_one()
    {
        var bridge = new VtResponseBridge(120, 32);
        Assert.Equal("\u001b[1;1R", bridge.Feed("\u001b[6n"));
    }

    [Fact]
    public void Cursor_is_tracked_through_text_cr_lf_and_csi_moves()
    {
        var bridge = new VtResponseBridge(40, 12);

        Assert.Equal("\u001b[1;4R", bridge.Feed("abc\u001b[6n"));

        bridge.Feed("\r\n");
        Assert.Equal("\u001b[2;1R", bridge.Feed("\u001b[6n"));

        bridge.Feed("\u001b[5;7H");
        Assert.Equal("\u001b[5;7R", bridge.Feed("\u001b[6n"));

        bridge.Feed("\u001b[2C");
        Assert.Equal("\u001b[5;9R", bridge.Feed("\u001b[6n"));

        bridge.Feed("\u001b[1A");
        Assert.Equal("\u001b[4;9R", bridge.Feed("\u001b[6n"));
    }

    [Fact]
    public void Dsr_split_across_chunks_is_answered_once_the_sequence_completes()
    {
        var bridge = new VtResponseBridge();
        Assert.Equal(string.Empty, bridge.Feed("prompt \u001b["));
        Assert.Equal(string.Empty, bridge.Feed("6"));
        Assert.Equal("\u001b[1;8R", bridge.Feed("n rest"));
    }

    [Fact]
    public void Multiple_queries_and_osc_titles_do_not_confuse_the_cursor()
    {
        var bridge = new VtResponseBridge(80, 24);
        var reply = bridge.Feed("\u001b]0;window title\u0007hi\u001b[6n\u001b[6n");
        Assert.Equal("\u001b[1;3R\u001b[1;3R", reply);
    }

    [Fact]
    public void Wrapping_and_clamping_keep_the_reply_inside_the_window()
    {
        var bridge = new VtResponseBridge(4, 2);
        bridge.Feed("abcd");
        Assert.Equal("\u001b[2;1R", bridge.Feed("\u001b[6n"));

        bridge.Feed("\u001b[99;99H");
        Assert.Equal("\u001b[2;4R", bridge.Feed("\u001b[6n"));

        bridge.Resize(2, 1);
        Assert.Equal("\u001b[1;2R", bridge.Feed("\u001b[6n"));
    }
}
