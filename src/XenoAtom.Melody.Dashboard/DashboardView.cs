// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using System.Globalization;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using static XenoAtom.Melody.Dashboard.Palette;

namespace XenoAtom.Melody.Dashboard;

/// <summary>The picture of a <see cref="DashboardState"/>: the services at the top, the buttons below them, and the messages in the rest.</summary>
internal static class DashboardView
{
    /// <summary>Gets the place of a button in an image of this size.</summary>
    internal static Rectangle GetPlace(DashboardButton button, int width, int height) => new Layout(width, height).GetPlace(button);

    internal static void Draw(Canvas canvas, DashboardState state)
    {
        var layout = new Layout(canvas.Width, canvas.Height);
        canvas.Fill(new Rectangle(0, 0, canvas.Width, canvas.Height), Background);
        DrawHeader(canvas, layout, state);
        DrawServices(canvas, layout, state);
        DrawButtons(canvas, layout, state);
        DrawMessages(canvas, layout, state);
    }

    private static void DrawHeader(Canvas canvas, Layout layout, DashboardState state)
    {
        canvas.DrawText("XenoAtom.Melody", layout.Header, Accent, layout.Scale * 2);
        DrawAtRight(canvas, layout, DescribeTime(state), layout.Header, Text);
        DrawAtRight(canvas, layout, state.Address, layout.Header with { Y = layout.Header.Y + layout.LineHeight }, MutedText);
        if (state.Controllers.Length > 0) DrawControllers(canvas, layout, state.Controllers);
    }

    /// <summary>Gets the time in the zone of the machine. It says when this is UTC, because a machine has no other time until somebody sets one.</summary>
    internal static string DescribeTime(DashboardState state) =>
        state.Time is { } time ? $"{Format(time, "HH:mm", state.Zone)}{(state.Zone.HasSameRules(TimeZoneInfo.Utc) ? " UTC" : "")}" : "";

    private static string Format(DateTimeOffset time, string format, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(time, zone).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>Tells who can change the machine from outside now, between the title and the time.</summary>
    private static void DrawControllers(Canvas canvas, Layout layout, string controllers)
    {
        const int TitleLength = 32, TimeLength = 11, DotLength = 2;
        int size = BitmapFont8x8.GlyphWidth * layout.Scale, unit = layout.Scale;
        string text = Cut($"controlled by {controllers}", Math.Max(layout.Header.Width / size - TitleLength - TimeLength - DotLength, 0));
        Rectangle line = layout.Header with { Width = Math.Max(layout.Header.Width - TimeLength * size, 0) };
        DrawAtRight(canvas, layout, text, line, Text);

        // The font has no dot.
        var dot = new Rectangle(line.Right - (text.Length + DotLength) * size, line.Y, size, size);
        canvas.Fill(Rectangle.Inflate(dot, -2 * unit, 0), Good);
        canvas.Fill(Rectangle.Inflate(dot, -unit, -unit), Good);
        canvas.Fill(Rectangle.Inflate(dot, 0, -2 * unit), Good);
    }

    private static void DrawAtRight(Canvas canvas, Layout layout, string text, Rectangle line, uint color)
    {
        int width = BitmapFont8x8.MeasureWidth(text, layout.Scale);
        canvas.DrawText(text, new Rectangle(line.Right - width, line.Y, width, line.Height), color, layout.Scale);
    }

    private static void DrawServices(Canvas canvas, Layout layout, DashboardState state)
    {
        Rectangle line = DrawPanel(canvas, layout, layout.Services, "Services", state.ServicesFault, out int count);

        // The last line says how many have no place.
        int shown = state.Services.Length <= count ? state.Services.Length : Math.Max(count - 1, 0);
        foreach (ServiceStatus service in state.Services.AsSpan(0, shown))
        {
            canvas.DrawText(Describe(service, state.Zone), line, Text, layout.Scale);
            canvas.DrawText(service.State.ToString(), layout.SkipCharacters(line, 28), GetColor(service.State), layout.Scale);
            line.Y += layout.LineHeight;
        }
        if (shown < state.Services.Length && count > 0) canvas.DrawText($"and {state.Services.Length - shown} more", line, MutedText, layout.Scale);
    }

    /// <summary>Gets the line of a service, with a gap for its state.</summary>
    private static string Describe(ServiceStatus service, TimeZoneInfo zone)
    {
        string process = service.ProcessId is { } id ? $"process {id}" : "";
        string restarts = service.Restarts > 0 ? $"{service.Restarts} restarts" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{Cut(service.Id, 27),-39}{Format(service.Since, "HH:mm:ss", zone)}  {process,-16}{restarts}");
    }

    private static void DrawButtons(Canvas canvas, Layout layout, DashboardState state)
    {
        bool isStarting = state.Starting is not null;
        foreach (DashboardButton button in DashboardButton.All)
        {
            Rectangle place = layout.GetPlace(button);
            canvas.Fill(place, state.Hovered == button && !isStarting ? HoveredButtonBackground : ButtonBackground);
            canvas.DrawBorder(place, isStarting ? Border : Accent, layout.Scale);
            canvas.DrawText(state.Starting == button ? "Starting" : button.Text, layout.GetContent(place), isStarting ? MutedText : Text, layout.Scale);
        }

        Rectangle last = layout.GetPlace(DashboardButton.All[^1]), text = layout.GetContent(last);
        Rectangle hint = Rectangle.FromLTRB(last.Right + layout.Margin, text.Top, layout.Header.Right, text.Bottom);
        if (state.StartFault is null) canvas.DrawText("Enter starts the demo, and S opens the settings", hint, MutedText, layout.Scale);
        else canvas.DrawText(ToLine(state.StartFault), hint, Bad, layout.Scale);
    }

    private static void DrawMessages(Canvas canvas, Layout layout, DashboardState state)
    {
        Rectangle line = DrawPanel(canvas, layout, layout.Messages, "Messages", state.MessagesFault, out int count);
        foreach (LogEntry message in state.Messages.AsSpan(Math.Max(state.Messages.Length - count, 0)))
        {
            canvas.DrawText(string.Create(CultureInfo.InvariantCulture, $"{Format(message.Time, "HH:mm:ss", state.Zone)} {Cut(message.Component, 18)}"), line, MutedText, layout.Scale);
            canvas.DrawText(ToLine(message.Text), layout.SkipCharacters(line, 28), GetColor(message.Level), layout.Scale);
            line.Y += layout.LineHeight;
        }
    }

    /// <summary>Draws an empty panel with its title, and with a fault instead of the first line.</summary>
    /// <param name="count">How many lines have a place.</param>
    /// <returns>The first line of the content.</returns>
    private static Rectangle DrawPanel(Canvas canvas, Layout layout, Rectangle panel, string title, string? fault, out int count)
    {
        canvas.Fill(panel, PanelBackground);
        canvas.DrawBorder(panel, Border, layout.Scale);
        Rectangle content = layout.GetContent(panel);
        Rectangle line = content with { Height = layout.LineHeight };
        canvas.DrawText(title, line, Accent, layout.Scale);
        line.Y += layout.LineHeight;
        count = Math.Max(content.Height / layout.LineHeight - 1, 0);
        if (fault is null) return line;

        canvas.DrawText(ToLine(fault), line, Bad, layout.Scale);
        count = 0;
        return line;
    }

    private static uint GetColor(ServiceState state) => state switch
    {
        ServiceState.Ready => Good,
        ServiceState.Stopped => MutedText,
        ServiceState.Backoff or ServiceState.Failed => Bad,
        _ => Busy,
    };

    private static uint GetColor(LogLevel level) => level switch
    {
        >= LogLevel.Error => Bad,
        LogLevel.Warn => Busy,
        _ => Text,
    };

    /// <summary>Gets the first line of a text.</summary>
    private static ReadOnlySpan<char> ToLine(string text)
    {
        ReadOnlySpan<char> line = text;
        int end = line.IndexOfAny('\r', '\n');
        return end < 0 ? line : line[..end];
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];

    /// <summary>The places of the parts in an image. In a very small one, some are outside of it.</summary>
    private readonly struct Layout
    {
        internal Layout(int width, int height)
        {
            // 100 to 200 characters in a line, whatever the screen is.
            Scale = Math.Clamp(width / 800, 1, 8);
            Margin = 8 * Scale;
            int lineWidth = Math.Max(width - 2 * Margin, 0);
            Header = new Rectangle(Margin, Margin, lineWidth, 2 * LineHeight);

            int top = Header.Bottom + Margin;
            int buttonHeight = LineHeight + 2 * Margin;
            int left = Math.Max(height - top - buttonHeight - 3 * Margin, 0);
            Services = new Rectangle(Margin, top, lineWidth, left / 2);
            Buttons = new Rectangle(Margin, Services.Bottom + Margin, lineWidth, buttonHeight);
            Messages = new Rectangle(Margin, Buttons.Bottom + Margin, lineWidth, left - left / 2);
        }

        internal int Scale { get; }

        internal int Margin { get; }

        internal int LineHeight => (BitmapFont8x8.GlyphHeight + 2) * Scale;

        internal Rectangle Header { get; }

        internal Rectangle Services { get; }

        /// <summary>Gets the row with all buttons.</summary>
        internal Rectangle Buttons { get; }

        internal Rectangle Messages { get; }

        internal Rectangle GetPlace(DashboardButton button)
        {
            int x = Buttons.X;
            foreach (DashboardButton other in DashboardButton.All)
            {
                int width = BitmapFont8x8.MeasureWidth(other.Text, Scale) + 2 * Margin;
                if (other == button) return Buttons with { X = x, Width = width };
                x += width + Margin;
            }
            throw new ArgumentException($"'{button.Text}' is not a button of the dashboard.", nameof(button));
        }

        internal Rectangle GetContent(Rectangle area) => Rectangle.Inflate(area, -Margin, -Margin);

        internal Rectangle SkipCharacters(Rectangle line, int count)
        {
            int width = count * BitmapFont8x8.GlyphWidth * Scale;
            return line with { X = line.X + width, Width = line.Width - width };
        }
    }
}
