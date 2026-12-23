using System.Windows.Media;
using DrawingColor = System.Drawing.Color;
using WinForms = System.Windows.Forms;

namespace PrivateNetRouting.App;

/// <summary>
/// The tray menu in the colours of the application: a WinForms strip takes no WPF styles, so the
/// App.xaml tokens are handed to its renderer here. Created on the UI thread.
/// </summary>
internal sealed class DarkMenuRenderer : WinForms.ToolStripProfessionalRenderer
{
    private readonly DrawingColor _text = Of(Theme.Text);
    private readonly DrawingColor _disabledText = Of(Theme.Idle);

    public DarkMenuRenderer()
        : base(new Colors()) => RoundedEdges = false;

    protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
    {
        // the base class paints a disabled item in the system's grey, made for a light menu
        WinForms.TextRenderer.DrawText(
            e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? _text : _disabledText, e.TextFormat);
    }

    private static DrawingColor Of(Brush brush)
    {
        var color = ((SolidColorBrush)brush).Color;
        return DrawingColor.FromArgb(color.A, color.R, color.G, color.B);
    }

    private sealed class Colors : WinForms.ProfessionalColorTable
    {
        private readonly DrawingColor _surface = Of(Theme.Of("Brush.Band"));
        private readonly DrawingColor _border = Of(Theme.Of("Brush.ControlBorder"));
        private readonly DrawingColor _hover = Of(Theme.Of("Brush.ControlHover"));

        public override DrawingColor ToolStripDropDownBackground => _surface;

        public override DrawingColor ImageMarginGradientBegin => _surface;

        public override DrawingColor ImageMarginGradientMiddle => _surface;

        public override DrawingColor ImageMarginGradientEnd => _surface;

        public override DrawingColor MenuBorder => _border;

        public override DrawingColor MenuItemBorder => _hover;

        public override DrawingColor MenuItemSelected => _hover;

        public override DrawingColor MenuItemSelectedGradientBegin => _hover;

        public override DrawingColor MenuItemSelectedGradientEnd => _hover;

        public override DrawingColor SeparatorDark => _border;

        public override DrawingColor SeparatorLight => _border;
    }
}
