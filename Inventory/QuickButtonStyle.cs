using System.Drawing.Drawing2D;
using System.Globalization;
using Inventory.Models;

namespace Inventory
{
    // One look for quick buttons and tabs: on the cashier screen and in the back office preview
    public static class QuickButtonStyle
    {
        // A light blue, framed in blue: the classic till button (a button with no color of its own, nor its tab)
        public static readonly Color DefaultColor = Color.FromArgb(232, 239, 249);
        public static readonly Color Dark = Color.FromArgb(22, 32, 43);
        public static readonly Color Accent = Color.FromArgb(34, 139, 117);

        /// <summary>Settings key: item buttons per row on the cashier screen.</summary>
        public const string ColumnsSetting = "pos_quick_columns";
        public const int DefaultColumns = 3;
        public const int MinColumns = 2;
        public const int MaxColumns = 10;

        // Swatches offered in the back office
        public static readonly Color[] Palette =
        {
            DefaultColor,
            Color.FromArgb(58, 125, 44),     // green - salads, vegetables
            Color.FromArgb(139, 90, 20),     // brown - bakery
            Color.FromArgb(45, 106, 79),     // dark green
            Color.FromArgb(29, 78, 160),     // blue - drinks
            Color.FromArgb(122, 46, 94),     // plum - offers
            Color.FromArgb(192, 57, 43),     // red - meat
            Color.FromArgb(230, 126, 34),    // orange
            Color.FromArgb(241, 196, 15),    // yellow - fruit
            Accent,
            Dark,
        };

        /// <summary>'#RRGGBB' to a color; DefaultColor when empty or not valid.</summary>
        public static Color Parse(string? hex)
        {
            if (hex is { Length: 7 } && hex[0] == '#'
                && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                return Color.FromArgb(255, Color.FromArgb(rgb));
            return DefaultColor;
        }

        /// <summary>The '#RRGGBB' to save; null for the default color.</summary>
        public static string? ToHex(Color color) =>
            color.ToArgb() == DefaultColor.ToArgb() ? null : $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>White text on dark colors, dark text on light ones.</summary>
        public static Color TextColorFor(Color back) =>
            back.R * 0.299 + back.G * 0.587 + back.B * 0.114 < 150 ? Color.White : Dark;

        /// <summary>The color a button shows: its own, else its tab's.</summary>
        public static Color ButtonColor(QuickButtonModel item, string? tabColor) => Parse(item.Color ?? tabColor);

        /// <summary>The second line of a button: price, "price / kg" or "price?".</summary>
        public static string PriceText(QuickButtonModel item) =>
            item.AskPrice ? "price?" : $"{item.SalePrice:#,0}{(item.IsWeighted ? " / " + item.BaseUnit : string.Empty)}";

        /// <summary>The border of a button in the default color: a clear blue frame, like a cell of a grid.</summary>
        public static readonly Color DefaultBorder = Color.FromArgb(120, 145, 185);

        // Font sizes a button's text may take: the largest at which the whole text (wrapped on words) fits
        private const float MaxFontSize = 11F, MinFontSize = 7.5F;

        public static void Apply(Button button, QuickButtonModel item, string? tabColor)
        {
            var back = ButtonColor(item, tabColor);
            // The name, wrapped on as many lines as needed; the price under it when the button shows it
            button.Text = item.ShowPrice ? $"{item.DisplayText}\n{PriceText(item)}" : item.DisplayText;
            button.BackColor = back;
            button.ForeColor = TextColorFor(back);
            button.Font = new Font("Segoe UI Semibold", MaxFontSize, FontStyle.Bold);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = back.ToArgb() == DefaultColor.ToArgb() ? DefaultBorder : ControlPaint.Dark(back, 0.05f);
            button.UseVisualStyleBackColor = false;
            button.TabStop = false;
            button.AutoEllipsis = false;
            button.UseMnemonic = false;            // "&" in a name shows as is
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.Padding = new Padding(1);
            button.SizeChanged -= FitOnResize;
            button.SizeChanged += FitOnResize;
            FitText(button);
        }

        private static void FitOnResize(object? sender, EventArgs e)
        {
            if (sender is Button button) FitText(button);
        }

        /// <summary>Shrinks the button's font (11 down to 7.5 pt) until its whole text fits, wrapped on words.</summary>
        public static void FitText(Button button)
        {
            var room = new Size(button.Width - 10, button.Height - 8);
            if (room.Width <= 0 || room.Height <= 0 || string.IsNullOrEmpty(button.Text)) return;
            const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;

            var size = MaxFontSize;
            for (; size > MinFontSize; size -= 0.5F)
            {
                using var font = new Font(button.Font.FontFamily, size, button.Font.Style);
                var needed = TextRenderer.MeasureText(button.Text, font, new Size(room.Width, int.MaxValue), flags);
                if (needed.Width <= room.Width && needed.Height <= room.Height) break;
            }
            if (Math.Abs(button.Font.Size - size) < 0.01F) return;
            var old = button.Font;
            button.Font = new Font(old.FontFamily, size, old.Style);
            old.Dispose();
        }

        /// <summary>A tab: outlined in its color; the open tab is filled with it.</summary>
        public static void ApplyGroup(Button button, string name, string? color, bool selected)
        {
            var tab = Parse(color);
            var accent = tab.ToArgb() == DefaultColor.ToArgb() ? Dark : tab;
            button.Text = name;
            button.BackColor = selected ? accent : Color.White;
            button.ForeColor = selected ? TextColorFor(accent) : Dark;
            button.Font = new Font("Segoe UI Semibold", 10.5F, FontStyle.Bold);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = selected ? 0 : 2;
            button.FlatAppearance.BorderColor = accent;
            button.UseVisualStyleBackColor = false;
            button.TabStop = false;
            button.AutoEllipsis = true;
        }

        /// <summary>A rounded rectangle path for custom drawing.</summary>
        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            var d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        /// <summary>A small filled square, for menus.</summary>
        public static Bitmap Swatch(Color color, int size = 16)
        {
            var bitmap = new Bitmap(size, size);
            using var g = Graphics.FromImage(bitmap);
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, 0, 0, size - 1, size - 1);
            g.DrawRectangle(Pens.Gray, 0, 0, size - 1, size - 1);
            return bitmap;
        }
    }
}
