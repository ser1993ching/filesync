using FileSync.Abstractions.Ipc;

namespace FileSync.Ui;

/// <summary>
/// 「只读提示」浮层（用户要求：只读的情况下要在 UI 上提示哪个文件能访问但没有写入权限）。
///
/// 触发点：预览 / 执行失败且 <see cref="RunProgress.ReadOnlyAccess"/> 非空 ——
/// Host 在权限不足失败时已经把「能访问但写不了」的文件列出来了，
/// 这里用模态浮层逐行展示（可滚动），底栏同时留一行摘要。
/// </summary>
internal sealed partial class Win32Window
{
    private readonly UiReadOnlyNotice _readOnlyNotice = new();

    /// <summary>失败带回只读诊断就弹出提示（没有报告时什么都不做）。</summary>
    private void ShowReadOnlyNoticeIfAny(RunProgress? progress)
    {
        var reports = progress?.ReadOnlyAccess;

        if (reports is null || reports.Count == 0)
        {
            return;
        }

        _readOnlyNotice.Open(reports, "运行因权限不足失败。下列文件能够访问（可读），但没有写入权限：");
    }

    /// <summary>当前尺寸下正文区可显示的行数（绘制与键盘滚动共用同一份口径）。</summary>
    private int ReadOnlyVisibleRows()
    {
        var area = UiOverlays.ReadOnlyArea(_layout.ClientWidth, _layout.ClientHeight);
        var close = UiOverlays.ReadOnlyCloseButton(area, _dpi);
        var rowHeight = _layout.RowHeight;

        // 与 DrawReadOnlyNoticeOverlay 的布局一致：标题行 + 提示行 + 分隔线上下留白。
        var contentTop = area.Top + 10 + (rowHeight * 2) + 8;
        var limit = close.Top - 4;

        return Math.Max(1, (limit - contentTop) / Math.Max(1, rowHeight));
    }

    private void DrawReadOnlyNoticeOverlay(IntPtr dc)
    {
        var areaRect = UiOverlays.ReadOnlyArea(_layout.ClientWidth, _layout.ClientHeight);
        var area = ToRect(areaRect);

        DrawPanel(dc, area, ColorBackground);
        DrawFrame(dc, area, ColorAccent);

        var close = UiOverlays.ReadOnlyCloseButton(areaRect, _dpi);
        var rowHeight = _layout.RowHeight;
        var left = area.Left + 14;
        var right = area.Right - 14;
        var y = area.Top + 10;

        DrawTextBlock(
            dc,
            new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
            $"只读提示 · {_readOnlyNotice.Title}",
            ColorText,
            _fontBold,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight;

        var total = _readOnlyNotice.Lines.Count;
        var visible = ReadOnlyVisibleRows();
        var first = Math.Clamp(_readOnlyNotice.Scroll, 0, Math.Max(0, total - 1));
        var last = Math.Min(total, first + visible);
        var range = total == 0 ? "0 / 0" : $"{first + 1}–{last} / {total}";

        DrawTextBlock(
            dc,
            new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
            $"↑↓ / PgUp PgDn / Home End 滚动，Enter / Esc 关闭    第 {range} 行",
            ColorMuted,
            _fontCaption,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS);
        y += rowHeight + 2;

        DrawPanel(dc, new Rect { Left = left, Top = y, Right = right, Bottom = y + 1 }, ColorBorder);
        y += 6;

        var limit = close.Top - 4;

        for (var i = first; i < last && y + rowHeight <= limit; i++)
        {
            var line = _readOnlyNotice.Lines[i];

            DrawTextBlock(
                dc,
                new Rect { Left = left, Top = y, Right = right, Bottom = y + rowHeight },
                line.Text,
                line.Emphasis ? ColorAccentText : ColorText,
                line.Emphasis ? _fontBold : _fontUi,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
            y += rowHeight;
        }

        DrawOverlayButton(dc, close, "关闭", primary: true);
    }
}
