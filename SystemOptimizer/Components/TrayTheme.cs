using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using DrawingColor = System.Drawing.Color;

namespace SystemOptimizer.Components;

public static class TrayTheme
{
    private static DrawingColor Color(FrameworkElement owner, string token)
    {
        var color = ((SolidColorBrush)owner.FindResource(token)).Color;
        return DrawingColor.FromArgb(color.A, color.R, color.G, color.B);
    }

    public static void Apply(FrameworkElement owner, Forms.ContextMenuStrip menu)
    {
        var background = Color(owner, "BgSecondary");
        menu.BackColor = background;
        menu.ForeColor = Color(owner, "TextPrimary");
        menu.Renderer = new Forms.ToolStripProfessionalRenderer(new TokenColorTable(background,
            Color(owner, "BgHover"), Color(owner, "BorderSubtle"))) { RoundedEdges = false };
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            item.BackColor = background;
            item.ForeColor = Color(owner, item.Tag as string ?? "TextPrimary");
        }
        menu.Invalidate();
    }

    private sealed class TokenColorTable(DrawingColor background, DrawingColor hover, DrawingColor border) : Forms.ProfessionalColorTable
    {
        public override DrawingColor MenuItemSelected => hover;
        public override DrawingColor MenuItemSelectedGradientBegin => hover;
        public override DrawingColor MenuItemSelectedGradientEnd => hover;
        public override DrawingColor MenuItemBorder => border;
        public override DrawingColor ToolStripDropDownBackground => background;
        public override DrawingColor ToolStripBorder => border;
        public override DrawingColor ImageMarginGradientBegin => background;
        public override DrawingColor ImageMarginGradientMiddle => background;
        public override DrawingColor ImageMarginGradientEnd => background;
    }
}
