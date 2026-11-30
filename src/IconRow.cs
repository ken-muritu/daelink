using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// Shows the panel's status lines ("USB tether: on   Wi-Fi: off ..." and "Battery 96% (charging) · 43.6 °C · Data: ...")
    /// with Windows' own system icons from the Segoe Fluent Icons font (Segoe MDL2 Assets on Windows 10), the same ones
    /// the taskbar uses. Text stays the full sentence, so screen readers and the tooltip read it as before.
    /// </summary>
    sealed class IconRow : Control
    {
        static readonly string IconFont = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        const char Usb = '', Wifi = '', Bluetooth = '', Signal = '', Thermometer = '', PhoneIcon = '';
        static readonly Color Off = Color.FromArgb(0xB4, 0xBB, 0xC6);
        readonly ToolTip tip = new ToolTip();

        public IconRow()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            tip.SetToolTip(this, Text);
            Invalidate();
        }

        protected override void OnForeColorChanged(EventArgs e) { base.OnForeColorChanged(e); Invalidate(); }

        /// <summary>Battery icon for a level: E850-E859 (0-90%), E83F full; charging E85A-E862.</summary>
        static char BatteryIcon(int level, bool charging)
        {
            level = Math.Max(0, Math.Min(100, level));
            if (charging) return (char)(0xE85A + Math.Min(8, level / 10));
            return level >= 95 ? '' : (char)(0xE850 + Math.Min(9, (level + 5) / 10));
        }

        /// <summary>Splits the text into (icon, label, colour) items.</summary>
        List<Tuple<char, string, Color>> Items()
        {
            var list = new List<Tuple<char, string, Color>>();
            var t = Text ?? "";
            var link = Regex.Matches(t, @"(USB tether|Wi-Fi|Bluetooth): (on|off)");
            if (link.Count > 0)
            {
                foreach (Match m in link)
                {
                    var name = m.Groups[1].Value;
                    bool on = m.Groups[2].Value == "on";
                    list.Add(Tuple.Create(name == "USB tether" ? Usb : name == "Wi-Fi" ? Wifi : Bluetooth, name == "USB tether" ? "Tether" : name, on ? Brand.Navy : Off));
                }
                return list;
            }
            foreach (var part in t.Split(new[] { " · " }, StringSplitOptions.RemoveEmptyEntries))
            {
                var b = Regex.Match(part, @"Battery (\d+)%");
                if (b.Success) { list.Add(Tuple.Create(BatteryIcon(int.Parse(b.Groups[1].Value), part.Contains("charging")), b.Groups[1].Value + "%", ForeColor)); continue; }
                if (part.Contains("°C")) { list.Add(Tuple.Create(Thermometer, part.Replace(" (hot)", ""), part.Contains("(hot)") ? Color.Firebrick : ForeColor)); continue; }
                if (part.StartsWith("Data: ")) { list.Add(Tuple.Create(Signal, part.Substring(6), ForeColor)); continue; }
                list.Add(Tuple.Create(PhoneIcon, part, ForeColor));
            }
            return list;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var icon = new Font(IconFont, Font.Size + 1.5f))
            {
                float x = 0, y = 0, lineH = Math.Max(icon.GetHeight(g), Font.GetHeight(g)) + 4;
                foreach (var it in Items())
                {
                    var iconW = TextRenderer.MeasureText(g, it.Item1.ToString(), icon, Size.Empty, TextFormatFlags.NoPadding).Width;
                    var textW = TextRenderer.MeasureText(g, it.Item2, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
                    var w = iconW + 4 + textW + 14;
                    if (x > 0 && x + w - 14 > Width) { x = 0; y += lineH; }
                    var iconColor = it.Item3 == Off ? Off : it.Item3 == ForeColor ? Brand.Navy : it.Item3;
                    TextRenderer.DrawText(g, it.Item1.ToString(), icon, new Point((int)x, (int)y + 1), iconColor, TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(g, it.Item2, Font, new Point((int)x + iconW + 4, (int)y + 2), it.Item3 == Off ? Off : it.Item3, TextFormatFlags.NoPadding);
                    x += w;
                }
            }
        }
    }
}
