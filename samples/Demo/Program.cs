using TaskbarWidget;

// A counter widget: click to increment, right-click to reset, drag to reorder,
// drag up off the taskbar to move it to another monitor.
int count = 0;
Widget? widget = null;

widget = new Widget("Demo", ui =>
{
    var t = ui.Theme;
    ui.Custom(18, 18, (g, s) =>
    {
        g.FillCircle(9, 9, 8, t.Accent.WithOpacity(0.25f + 0.35f * s.Hover));
        g.FillCircle(9, 9, 4 + s.Hover, t.Accent);
    }).OnClick(() => { count++; widget!.Invalidate(); })
      .Tooltip("Increment", "Click to add one");

    ui.Text($"{count}", new TextStyle(14, 600));
    ui.Tooltip("Demo widget", $"Count: {count}\nRight-click to reset · drag to reorder");
    ui.OnRightClick(() => { count = 0; widget!.Invalidate(); });
}, new WidgetOptions
{
    Menu = m => m.Item("Reset", () => { count = 0; widget!.Invalidate(); }),
    // Shown in the bubble when the widget is dragged off the taskbar (to move it to another monitor).
    DrawIcon = (g, size) =>
    {
        g.FillCircle(size / 2, size / 2, size / 2 - 2, g.Theme.Accent);
        var style = new TextStyle(13, 700);
        var (w, h) = g.MeasureText($"{count}", style);
        g.Text($"{count}", (size - w) / 2, (size - h) / 2, style, Color.White);
    },
});

widget.Show();
Widget.Run();
