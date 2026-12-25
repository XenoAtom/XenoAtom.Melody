// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using XenoAtom.Melody.Dashboard;
using XenoAtom.Melody.Services;
using static XenoAtom.Melody.Dashboard.Palette;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>The picture of a <see cref="PageState"/> in an image of a size: the title at the top, a panel with the rows of the page, a hint, and the buttons at the bottom.</summary>
internal sealed class PageView
{
    // With fewer characters in a row, a part of a line can be outside of it.
    internal const int MinColumns = 20;

    private const int HintRows = 2;

    private readonly PageState _state;
    private readonly PageContent _content;
    private readonly PageRow[] _rows;
    private readonly int _scale, _margin, _lineHeight, _rowCount, _columnCount;
    private readonly Rectangle _header, _panel, _hint;
    private readonly Rectangle[] _buttons;

    internal PageView(PageState state, int width, int height)
    {
        // As in the dashboard: 100 to 200 characters in a line, whatever the screen is.
        _state = state;
        _scale = Math.Clamp(width / 800, 1, 8);
        _margin = 8 * _scale;
        _lineHeight = (BitmapFont8x8.GlyphHeight + 2) * _scale;
        int lineWidth = Math.Max(width - 2 * _margin, 0), buttonHeight = _lineHeight + 2 * _margin;
        _header = new Rectangle(_margin, _margin, lineWidth, 2 * _lineHeight);
        int top = _header.Bottom + _margin, bottom = height - _margin - buttonHeight;
        _hint = new Rectangle(_margin, bottom - _margin - HintRows * _lineHeight, lineWidth, HintRows * _lineHeight);
        _panel = new Rectangle(_margin, top, lineWidth, Math.Max(_hint.Top - _margin - top, 0));

        _content = PageContent.Create(state);
        Rectangle text = GetContent(_panel);
        _columnCount = Math.Max(text.Width / GlyphWidth, 1);
        _rows = [.. _content.Lines.SelectMany(line => line.Wrap(_columnCount))];
        _rowCount = Math.Max(text.Height / _lineHeight, 0);
        // Several scroll events can arrive before even the first picture. Never jump over a part of the question.
        int requested = state.Page is QuestionPage && state.Question is not null ? Math.Min(state.Scroll, state.RowsSeen) : state.Scroll;
        Scroll = Math.Clamp(requested, 0, Math.Max(_rows.Length - _rowCount, 0));

        _buttons = new Rectangle[_content.Buttons.Length];
        int x = _margin;
        for (int i = 0; i < _buttons.Length; i++)
        {
            _buttons[i] = new Rectangle(x, bottom, _content.Buttons[i].Text.Length * GlyphWidth + 2 * _margin, buttonHeight);
            x = _buttons[i].Right + _margin;
        }
    }

    /// <summary>Gets the buttons in this picture.</summary>
    internal ReadOnlySpan<PageButton> Buttons => _content.Buttons;

    /// <summary>Gets the first row that the panel shows.</summary>
    internal int Scroll { get; }

    /// <summary>Gets how many rows a page up or down is. One row of before stays.</summary>
    internal int PageLength => Math.Max(_rowCount - 1, 1);

    /// <summary>Gets the number of the row after the last visible one.</summary>
    internal int RowsThrough => Math.Min(Scroll + _rowCount, _rows.Length);

    /// <summary>Gets whether the question and its buttons can be read. A password must be on the same screen as what it belongs to.</summary>
    internal bool CanRead => _rowCount > 0 && _columnCount >= MinColumns && (_buttons.Length == 0 || _buttons[^1].Right <= _panel.Right)
        && (_state.Page is not (ChangePage or EditPage { Shape: SettingShape.Secret }) || _rows.Length <= _rowCount);

    /// <summary>Gets whether the panel shows the last row. An image that is too small for text never does.</summary>
    internal bool IsAtEnd => CanRead && RowsThrough == _rows.Length;

    private int GlyphWidth => BitmapFont8x8.GlyphWidth * _scale;

    /// <summary>Gets what is at a place, or <see langword="null"/>.</summary>
    internal PageAction? Find(double x, double y)
    {
        var place = new Point((int)x, (int)y);
        for (int i = 0; i < _buttons.Length; i++)
        {
            if (_buttons[i].Contains(place)) return _content.Buttons[i].IsEnabled ? _content.Buttons[i].Action : null;
        }
        Rectangle text = GetContent(_panel);
        int row = (place.Y - text.Y) / _lineHeight;
        return text.Contains(place) && row < _rowCount && Scroll + row < _rows.Length ? _rows[Scroll + row].Action : null;
    }

    /// <summary>Gets the place of a button.</summary>
    internal Rectangle GetButton(PageCommand command) => _buttons[Array.FindIndex(_content.Buttons, button => button.Action.Command == command)];

    /// <summary>Goes to the next thing that the keyboard can choose, or to the one before, and shows its rows.</summary>
    /// <param name="step">1 or -1.</param>
    internal PageState Select(int step)
    {
        PageAction[] actions = [.. _content.Actions];
        if (actions.Length == 0) return _state with { Selected = null };
        int before = Array.IndexOf(actions, _state.Selected);
        return Select(actions[before < 0 ? (step > 0 ? 0 : actions.Length - 1) : (before + step + actions.Length) % actions.Length]);
    }

    /// <summary>Chooses something, and shows its rows.</summary>
    internal PageState Select(PageAction next)
    {
        int first = Array.FindIndex(_rows, row => row.Action == next), last = Array.FindLastIndex(_rows, row => row.Action == next);
        // In a field longer than the screen, show the cursor at the end rather than the beginning.
        int top = next.Command == PageCommand.Type ? Math.Max(first, last - _rowCount + 1) : first;
        return _state with { Selected = next, Scroll = first < 0 ? Scroll : Math.Min(Math.Max(Scroll, last - _rowCount + 1), top) };
    }

    internal void Draw(Canvas canvas)
    {
        canvas.Fill(new Rectangle(0, 0, canvas.Width, canvas.Height), Background);
        canvas.DrawText(_content.Title, _header, Accent, _scale * 2);
        DrawPanel(canvas);
        Rectangle line = _hint with { Height = _lineHeight };
        string hint = _state.Question is not null && !CanRead ? "The screen is too small to answer." : _content.Hint;
        foreach (PageRow row in new PageLine(0, new TextRun(hint, _state.IsProgramTyping ? Ink.Bad : Ink.Muted)).Wrap(Math.Max(_hint.Width / GlyphWidth, 1)).Take(HintRows))
        {
            DrawRow(canvas, row, line);
            line.Y += _lineHeight;
        }
        for (int i = 0; i < _buttons.Length; i++) DrawButton(canvas, _content.Buttons[i], _buttons[i]);
    }

    private void DrawPanel(Canvas canvas)
    {
        canvas.Fill(_panel, PanelBackground);
        canvas.DrawBorder(_panel, Border, _scale);
        Rectangle line = GetContent(_panel) with { Height = _lineHeight };
        foreach (PageRow row in _rows.AsSpan(Scroll, Math.Min(_rowCount, _rows.Length - Scroll)))
        {
            if (row.Action is { } action && (action == _state.Selected || action == _state.Hovered))
                canvas.Fill(line with { Y = line.Y - _scale }, action == _state.Selected ? HoveredButtonBackground : ButtonBackground);
            DrawRow(canvas, row, line);
            line.Y += _lineHeight;
        }
        if (_rows.Length <= _rowCount) return;

        // How much there is above and below.
        int height = _panel.Height - 2 * _scale;
        var track = new Rectangle(_panel.Right - 4 * _scale, _panel.Y + _scale, 3 * _scale, height);
        canvas.Fill(track with { Y = track.Y + (int)((long)height * Scroll / _rows.Length), Height = Math.Max((int)((long)height * _rowCount / _rows.Length), _scale) }, Accent);
    }

    private void DrawRow(Canvas canvas, PageRow row, Rectangle line)
    {
        line.X += row.Indent * GlyphWidth;
        line.Width -= row.Indent * GlyphWidth;
        foreach (TextRun run in row.Runs)
        {
            canvas.DrawText(run.Text, line, GetColor(run.Ink), _scale);
            line.X += run.Text.Length * GlyphWidth;
            line.Width -= run.Text.Length * GlyphWidth;
        }
    }

    private void DrawButton(Canvas canvas, PageButton button, Rectangle area)
    {
        bool isChosen = button.IsEnabled && (button.Action == _state.Selected || button.Action == _state.Hovered);
        canvas.Fill(area, isChosen ? HoveredButtonBackground : ButtonBackground);
        canvas.DrawBorder(area, !button.IsEnabled ? Border : button.Action == _state.Selected ? Text : Accent, _scale);
        canvas.DrawText(button.Text, GetContent(area), button.IsEnabled ? Text : MutedText, _scale);
    }

    private Rectangle GetContent(Rectangle area) => Rectangle.Inflate(area, -_margin, -_margin);

    private static uint GetColor(Ink ink) => ink switch
    {
        Ink.Foreign => Busy,
        Ink.Muted => MutedText,
        Ink.Accent => Accent,
        Ink.Good => Good,
        Ink.Bad => Bad,
        _ => Text,
    };
}
